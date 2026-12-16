# KKS RT Bridge

[简体中文](README.md) | **English**

A BepInEx mod that adds hardware ray tracing to Koikatsu Sunshine (Unity 2019.4, D3D11), plus a full rendering overhaul built on top of it.

The game itself runs on D3D11, which has no ray tracing API. This plugin opens a separate D3D12 device next to the game's D3D11 device, on the same GPU, to do DXR ray tracing.
The two sides exchange results through shared textures and shared synchronization objects, and the mod's own unified shaders take over the shading of characters and scenes.

The focus is on two things: **real-time ray tracing** (direct light, indirect light, reflections, light in the air) and **skin optics** (scattering, absorption and surface reflection of light in skin). Everything else is built around these two.

**Documentation site: <https://kksrt.kaltsit.dev/en/>** (player guide and design documents; the same content as `docs/` in this repository)

**Status: beta, in development.** Archives for players are on this repository's [Releases page](../../releases) (if there are no files there yet, nothing has been released); for installation, see [Installation](docs/玩家指南/安装.md).
The code, design documents and hand-over notes for each area are all in this repository, with the goal that other developers can read and take over the work. Developed and tested only on an RTX 4090 / Windows 11; requires a GPU that supports DXR 1.1 (NVIDIA RTX 20 series, AMD RX 6000 series, Intel Arc and later), see "Dependencies and prerequisite mods" below.

## What is included

| Area | Contents |
|---|---|
| Lighting and ray tracing core | D3D11↔D3D12 bridge, acceleration structures, light fixture detection and multiple lights, indirect light, light in the air, eye-adaptation exposure |
| Shaders and three styles | Unified shaders; three rendering styles: Anime / Realistic / Photoreal |
| Skin optics | Subsurface scattering, oil layer, skin tone rules, blood colour and veins; including soft tissue and mucosa |
| Liquids | In-house liquid simulation (Rust + D3D12), liquid physical properties, liquid surface shading; the neural network solver for gel-like liquids (RTMPM) is still at an early stage |
| Materials | Take-over of clothes, hair and scene objects; character card compatibility |
| Plugin system | Rule packs, SDK (C++ / C#), layered settings, control panel |
| Standalone renderer | Uses the game as an asset loader: multiple instances, fast loading, less memory |
| Bot and test tools | In-game scripted rendering, Python API, scheduling, look benchmark set |
| HDR and upscaling | HDR10 output; DLSS / FSR integration |
| Performance and VRAM | VRAM ledger, texture compression, hang dumps |

Descriptions, current state, code maps, constraints and starter prompts for each area are in **[`docs/open/`](docs/open/README.md)**.

## Which shaders are taken over automatically

Works out of the box, with no per-card setup. When a character appears, changes clothes or enters a map, the mod detects the materials and switches them to ray-traced versions, carrying over colours, textures, patterns and normals.

| Shader | Where it is common | How it is recognized |
|---|---|---|
| **Original Koikatsu**: `Shader Forge/main_*`, `Koikano/*`, and `main_item_studio` etc. used by Studio items | Official characters, most character cards, Studio items; old cards from Koikatsu 1 count too | List |
| **Vanilla Plus (V+)**: `xukmi/*`, including the Reflect (reflection) and Tess (tessellation) versions | Skin, hair, clothes and eyes of many custom cards | List; variants not on the list are recognized by their properties |
| **KKUTS / KKUSS**: `KKUTS`, `KKUTSalpha`, `KKUTShair`, `KKUSS` | Custom cards with a more anime look | List; skin has its own detection |
| **Az realistic shaders**: `Az/Standard*` (clothes, hair, items, eyes) | Custom cards with a more realistic look | List, and metallic and smoothness are translated |
| **IBL shaders**: `IBL_Shader`, `IBL_Shader_cutoff`, `IBL_Shader_alpha` | Some clothing and accessory mods | List, as above |
| **Stocking shader**: `Custom/MatCapStockingsFresnel_DoubleNormal_Safe` | Stockings bundled with a few cards | List, treated as sheer fabric |
| **Unity's built-in `Standard`**, and shaders with the same properties | Items, clothes, Studio objects | Properties |
| **Unknown shaders** | Various mods | Taken over if more than 60% of the properties match, see below |
| **Rooms, maps, Studio scenes** | Walls, floors, furniture, glass, plants, water surfaces, glowing signs and halos | Not by list, but by their properties and what they actually draw |

Effects that do not match (scrolling textures, noise, manga eyes, etc.) are left as they are; only their brightness is adjusted. When character cards and scenes are saved, the original shaders are switched back first, so **your cards are not modified**. Nothing is taken over in the character editor.

**How it works.** A shader is like a painter: it decides which parts get bright and which get dark when light falls on them. Every shader has a form whose fields have fixed names: main texture, colour, bump, metallic...
Many mod shaders are modified from the original Koikatsu shaders or Unity Standard, so their fields are almost the same, like charging ports of the same shape. We define "which fields there are" as a **protocol**:
for a shader we have never seen, as long as more than 60% of its fields match, it is taken over with the closest protocol and the contents are carried over field by field. Knowing one form means knowing a whole group of shaders that use it.

**Why replace them instead of keeping the original style.**

1. The original shaders were written without ray tracing; they cannot see the shadows, bounced light and reflections that ray tracing computes.
2. In many shaders light and shade are "painted on": when the light moves, they do not, and they clash with the ray-traced light and shade.
3. Brightness is measured on different scales; mixed together, eyebrows and accessories glow white like light bulbs at night.
4. A single card often mixes several shaders, each drawing in its own way, so the light and shade of the face and neck do not match. Only after unification do they look lit by the same lamp.

The cost: the light-shade boundaries, painted-on highlights and special effects unique to the original shaders will change. For an anime feel, use the default Anime style.
For details see [`docs/玩家指南/接管哪些着色器.md`](docs/玩家指南/接管哪些着色器.md); for the technical details see [`docs/materials/着色器协议.md`](docs/materials/着色器协议.md).

## Dependencies and prerequisite mods

### Required at runtime

| Name | Required? | Version used for development and testing | What it is for |
|---|---|---|---|
| Koikatsu Sunshine base game | **Required** | | Supports the main game `KoikatsuSunshine.exe` and Studio `CharaStudio.exe` |
| [BepInEx 5](https://github.com/BepInEx/BepInEx) (x64) | **Required** | 5.4.23.2 | Plugin loader; HarmonyX comes with it. BepInEx 6 is not supported |
| [KKSAPI](https://github.com/IllusionMods/IllusionModdingAPI) (`marco.kkapi`) | Recommended | 1.41 | Entry points in the character editor sidebar and the Studio toolbar, the "Character card" section in the panel, saving settings into character cards. Without it, everything else works as usual; open the panel with F7 |
| [BepisPlugins](https://github.com/IllusionMods/BepisPlugins) (ExtensibleSaveFormat) | Required if KKSAPI is installed | 20.0 | Prerequisite of KKSAPI; extended data in character cards is read and written through it |

There are no other mandatory prerequisite mods.

**Players with [HF Patch](https://github.com/ManlyMarco/KKS-HF_Patch) installed**: the prerequisites are already in place. HF Patch v2.2 (2026-09) for Koikatsu Sunshine ships BepInEx 5.4.23.5,
not BepInEx 6, so the "BepInEx 6 is not supported" note above does not apply; KKSAPI (1.48) and BepisPlugins (21.1.4) are also included. Tested with these three versions in the main game: it starts, and ray tracing, the three visual styles, FSR and the settings panel all work; the entry points in the character editor and Studio have not been tried with this set of versions yet.

### Works with these if installed, no effect if not

| Name | What it works with |
|---|---|
| [MaterialEditor](https://github.com/IllusionMods/KK_Plugins) (KK_Plugins, tested version 3.9.1) | Recognizes the materials and textures it replaces; registers the unified shaders' properties with it so they can be adjusted per material |
| VideoExport (tested version 1.3.0) | When recording frame by frame, each frame is first accumulated until noise-free, then handed to it |
| [ConfigurationManager](https://github.com/BepInEx/BepInEx.ConfigurationManager) (tested version 18.3) | This mod's settings can also be changed in its interface, including the hotkey that opens the panel |

### System and graphics API

| Item | Requirement |
|---|---|
| System | 64-bit Windows; tested only on Windows 11 |
| Graphics API | Direct3D 11 (the game itself) and Direct3D 12 (feature level 12_0) |
| Ray tracing | **DXR 1.1** (`D3D12_RAYTRACING_TIER_1_1`). If not supported, ray tracing turns off automatically and the game runs with its original visuals |
| GPU | DXR 1.1 capable: NVIDIA RTX 20 series and later, AMD RX 6000 series and later, Intel Arc. GTX 10 / 16 series only have DXR 1.0 and will not work. Tested only on an RTX 4090 |
| VRAM | Depends on screen resolution and whether upscaling is on: 1080p from 6 GB, 2K 6–8 GB, 4K conservatively 10–12 GB, 4K with many characters 16–20 GB or more; upscaling mainly saves frame time, and saves only about 1 GB of VRAM at 1080p. Based on measured peaks on a 4090, see [`Can my PC run it`](docs/玩家指南/我的电脑能用吗.md) |
| Upscaling (optional) | FSR: runtime libraries from AMD FidelityFX SDK 2.3.0; DLSS: NVIDIA Streamline 2.14.16 plus `nvngx_dlss.dll` 310.9.16, requires an RTX GPU. See [`docs/上手/超分运行库.md`](docs/上手/超分运行库.md) |

For the additional tools needed to build from source, see "Building" below. When building, the test copy must contain KKSAPI and BepisPlugins, because the C# plugin references their assemblies.

## Known issues, to-do and performance optimizations

Full text in [Known issues, to-do and performance optimizations](docs/玩家指南/已知不足与计划.md). Key points:

- **Known issues**: tested only on an RTX 4090 / Windows 11; metering and auto exposure still have quite a few problems (brightness flickering, over-exposed close-ups, brightness differing between styles); dark interiors still have noise (reduced); hair and clothes look greyish, some brown hair looks golden yellow;
  with upscaling, about 6 rows of coloured noise at the top of the image and flickering of distant foliage; Studio temporarily uses FSR instead of DLSS; liquids are still at an early stage.
- **To-do**: one-click installation of RTMPM in the settings panel; **flesh physics collision** (collision and deformation between bodies, and between bodies and liquids); liquids in the ray-traced scene;
  ray-traced subsurface scattering; greyish hair and clothes; VRAM tiers (12 GB / 8 GB cards); 4K at 60 / 120 fps.
- **Performance optimizations over the original game**: this is a ray tracing mod, but it also fixes a number of performance problems in the original game: multithreaded dynamic bones (12 characters 50.4 → 3.3 ms),
  blend shapes moved to the GPU, character card textures compressed to BC7 and decoded in the background (775 → 194 MB), reclaiming textures dropped by outfit changes (13.5 → 9.6 GB),
  characters no longer drawn twice into the original shadow maps (57.5 → 44.4 ms), idle cameras and image effects turned off, no MSAA on cameras that draw nothing (saves about 800 MB at 4K),
  no outlines on distant characters, ray tracing not restarted on map changes, and DLSS / FSR upscaling.

## Directory layout

```
native\          原生桥（C++17）、DXR 着色器（HLSL）、液体宿主（native\rust，Rust）
managed\         BepInEx 插件（C#）
unity\KKSUnified 统一着色器的 Unity 工程（打成着色器包）
standalone\      独立渲染器（宿主、加载器、补丁器、贴图缓存）
sdk\             给第三方插件的 SDK 与示例、规则的 JSON Schema
rules\           默认规则包；rules-extra\ 为示例扩展包
tools\           bot（tools\rtbot）、独立渲染器的启动与调度（tools\standalone）、液体离线工具、发布脚本等
webui\           控制面板的网页界面
docs\            设计文档；docs\open 为接手指南
test\            不开游戏的桥接测试程序
```

In English:

| Folder | Contents |
|---|---|
| `native\` | Native bridge (C++17), DXR shaders (HLSL), liquid host (`native\rust`, Rust) |
| `managed\` | BepInEx plugin (C#) |
| `unity\KKSUnified` | Unity project for the unified shaders (built into a shader bundle) |
| `standalone\` | Standalone renderer (host, loader, patcher, texture cache) |
| `sdk\` | SDK and samples for third-party plugins, JSON Schema for rules |
| `rules\` | Default rule pack; `rules-extra\` is a sample extension pack |
| `tools\` | Bot (`tools\rtbot`), standalone renderer launch and scheduling (`tools\standalone`), offline liquid tools, release scripts, etc. |
| `webui\` | Web interface of the control panel |
| `docs\` | Design documents; `docs\open` is the hand-over guide |
| `test\` | Bridge test program that runs without the game |

## Building

First tell the scripts where your game is: copy `local.paths.example.json` to `local.paths.json` and change it to your own paths
(test copy, shared state directory, the copy of the game you play yourself). The repository does not hard-code drive letters or user directories, see [`docs/open/本机路径配置.md`](docs/open/本机路径配置.md).

Requirements: Visual Studio 2022 (Desktop development with C++ + Roslyn), Windows SDK (with `dxc.exe` and `dxil.dll`), Rust 1.97+,
a copy of Koikatsu Sunshine with BepInEx 5, KKSAPI and BepisPlugins installed (the C# plugin build references them and the game's assemblies);
DirectX-Headers 1.619.1 (extract to `third_party\DirectX-Headers\`, see [`THIRD_PARTY.md`](THIRD_PARTY.md)); rebuilding the shader bundle also needs Unity 2019.4.

```
.\build.ps1                       # DXR 着色器 + 原生 DLL + C# 插件 + 测试程序，产物在 bin\KKS_RTBridge
.\build_shaders.ps1                # 第一次编译、以及改了 unity\ 下的着色器之后：打着色器包 kks_unified.unity3d
.\tools\rtbot\build_bot.ps1        # 测试用的 bot 插件
```

- `build.ps1`: DXR shaders + native DLL + C# plugin + test program; output in `bin\KKS_RTBridge`.
- `build_shaders.ps1`: on the first build, and after changing shaders under `unity\`: builds the shader bundle `kks_unified.unity3d`.
- `tools\rtbot\build_bot.ps1`: the bot plugin used for testing.

Rust dependencies are built with `--offline --locked`: on a new machine, run `cargo fetch` once in `native\rust` first.

To verify the bridge without starting the game:

```
bin\test\BridgeTest.exe bin\KKS_RTBridge\KKS_RTBridgeNative.dll
```

A final line of `PASS` means D3D11↔D3D12 sharing and DXR work on this GPU.

## Installation (for testing)

First install the [prerequisites](#依赖和前置-mod), then put `bin\KKS_RTBridge` into the game's `BepInEx\plugins`. It is recommended to install only into a separate copy of the game used for testing.
Upscaling is optional: the DLSS / FSR runtime libraries are not distributed with the repository, see [`THIRD_PARTY.md`](THIRD_PARTY.md).

The character cards and scenes referenced in job files and scripts are assets on the original development machine (not included in the repository); replace them with ones you have.

## Documentation

The documentation is a Material for MkDocs site with its sources in `docs\`: run `pip install -r tools\docs\requirements.txt`, then `mkdocs serve`,
and open `http://127.0.0.1:8000` in a browser. You can also read the Markdown directly:

- [`docs/上手/index.md`](docs/上手/index.md): install tools, configure paths, build, verify

- [`docs/open/README.md`](docs/open/README.md): hand-over guide (start here)
- [`docs/open/协作方式.md`](docs/open/协作方式.md): how several lines of work are developed in parallel, merge and acceptance rules
- [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md): structure, per-frame data flow, unit and exposure conventions, debug views
- [`docs/REFERENCES.md`](docs/REFERENCES.md): the papers the implementation is based on
- [`COMPAT.md`](COMPAT.md): lessons on character card compatibility
- [`docs/工作记录/`](docs/工作记录/README.md): project history (phases in chronological order, the course of each line of work)

## License

[MIT](LICENSE). For third-party content and its licenses, see [`THIRD_PARTY.md`](THIRD_PARTY.md).
This project contains no source code from NVIDIA NRD / RTX SDK; the related algorithms are implemented independently from published papers.

This project is not affiliated with ILLUSION / ILLGAMES, and the repository contains no game assets. Koikatsu Sunshine is an adult game, and some documents deal with rendering adult content.
