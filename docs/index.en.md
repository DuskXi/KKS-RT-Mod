---
hide:
  - navigation
---

# KKS RT Bridge { #kks-rt-bridge }

<p class="kks-lead">
A BepInEx mod that adds hardware ray tracing to Koikatsu Sunshine (Unity 2019.4, D3D11), plus a full rendering overhaul built on top of it:
the game runs on D3D11, the plugin opens a separate D3D12 device on the same GPU for DXR ray tracing, the two sides exchange results through shared textures, and the mod's own unified shaders take over the shading of characters and scenes.
</p>

The focus is on two things: **real-time ray tracing** (direct light, indirect light, reflections, light in the air) and **skin optics** (scattering, absorption and surface reflection of light in skin). Everything else is built around them.

!!! note "Status"
    A beta under development. The archives for players are on the Releases page of the GitHub repository (if there are no files there yet, nothing has been released yet). This site is the project's documentation: how the code is organized, how far each area has got, and what you need to know to take one over.
    Developed and tested only on an RTX 4090 / Windows 11. Requires a GPU that supports DXR.

## Where to start { #从哪里开始 }

<div class="kks-cards">
<a href="玩家指南/"><strong>Player guide</strong><span>For players who just want to install and play: system requirements, installation, the settings panel, upscaling, common picture settings, troubleshooting. No technical knowledge needed.</span></a>
<a href="玩家指南/接管哪些着色器/"><strong>Which shaders are taken over automatically</strong><span>The list of supported shaders, how a "protocol" is used to recognize shaders it has never seen, and why they are replaced instead of keeping the original style.</span></a>
<a href="上手/"><strong>Getting started</strong><span>What to install, how to build, how to configure the paths on your own machine, and how to check that the bridge works.</span></a>
<a href="open/"><strong>Area guides</strong><span>One page for each of the eleven areas: what it is, current state, code map, constraints and pitfalls. Start here if you want to take over a part.</span></a>
<a href="插件开发/"><strong>Plugin development</strong><span>Extending the mod without changing or building it: rule packs, C# and C/C++ plugins, hooking up custom shaders, and the limits of what can and cannot be done.</span></a>
<a href="代码导览/"><strong>Code tour</strong><span>What each directory is, where the entry points are, where to start reading; a section-by-section tour of the two large files, the native bridge and the plugin.</span></a>
<a href="设计文档/"><strong>Design documents</strong><span>Plans, research, measurement reports and manuals grouped by topic: the details behind the area guides.</span></a>
<a href="提示词/"><strong>Prompts</strong><span>Kick-off prompts for AI collaborators, one per area; paste one into a new session to pick up the work.</span></a>
<a href="工作记录/"><strong>Work log</strong><span>The project history, rewritten: a chronological history of stages, and the course of each work line from its start to now.</span></a>
<a href="ARCHITECTURE/"><strong>Architecture and conventions</strong><span>Structure, per-frame data flow, unit and exposure conventions, debug views. Read this page before reading the code.</span></a>
</div>

## The eleven areas { #十一个领域 }

| Area | Contents |
|---|---|
| [Lighting and RT core](open/光照与光追核心.md) | D3D11↔D3D12 bridge, acceleration structures, light recognition and multiple lights, indirect light, light in the air, eye-adaptation exposure |
| [Shaders and styles](open/着色器与风格.md) | Unified shaders; the three rendering styles Anime / Realistic / Photoreal |
| [Skin](open/皮肤.md) | Subsurface scattering, oil layer, skin tone rules, blood colour and veins |
| [Soft tissue and mucosa](open/私处与乳房.md) | A branch of skin optics: per-tissue scattering parameters, surface micro-relief and body hair geometry |
| [Liquids](open/液体.md) | In-house liquid simulation (Rust + D3D12), liquid physical properties, liquid surface shading; the neural-network solver for gel-like liquids (RTMPM) is still at an early stage |
| [Materials](open/材质.md) | Taking over clothes, hair and scene objects; character card compatibility |
| [Plugin system](open/插件系统.md) | Rule packs, SDK (C++ / C#), settings layers, control panel |
| [Standalone renderer](open/独立渲染器.md) | Using the game as an asset loader: multiple instances, fast loading, less memory |
| [Bot and test tools](open/bot与测试工具.md) | Scripted in-game rendering, Python API, scheduling, look benchmark set |
| [HDR and upscaling](open/HDR与超分.md) | HDR10 output; DLSS / FSR integration |
| [Performance and VRAM](open/性能与显存.md) | VRAM ledger, texture compression, hang dumps |

## Repository layout { #仓库目录 }

```
native\          原生桥（C++17）、DXR 着色器（HLSL）、液体宿主（native\rust，Rust）
managed\         BepInEx 插件（C#）
unity\KKSUnified 统一着色器的 Unity 工程（打成着色器包）
standalone\      独立渲染器（宿主、加载器、补丁器、贴图缓存）
sdk\             给第三方插件的 SDK 与示例、规则的 JSON Schema
rules\           默认规则包；rules-extra\ 为示例扩展包
tools\           bot（tools\rtbot）、独立渲染器的启动与调度（tools\standalone）、液体离线工具、发布脚本等
webui\           控制面板的网页界面
docs\            本站的源文件
test\            不开游戏的桥接测试程序
```

In English:

- `native\`: native bridge (C++17), DXR shaders (HLSL), liquid host (`native\rust`, Rust)
- `managed\`: BepInEx plugin (C#)
- `unity\KKSUnified`: Unity project for the unified shaders (built into a shader bundle)
- `standalone\`: standalone renderer (host, loader, patcher, texture cache)
- `sdk\`: SDK and samples for third-party plugins, JSON Schema for rules
- `rules\`: default rule pack; `rules-extra\` holds sample extension packs
- `tools\`: bot (`tools\rtbot`), standalone renderer launch and scheduling (`tools\standalone`), offline liquid tools, release scripts, etc.
- `webui\`: web interface of the control panel
- `docs\`: source files of this site
- `test\`: bridge test programs that run without the game

## License { #许可证 }

MIT. Third-party content and its licenses are listed in `THIRD_PARTY.md` in the repository root. This project contains no source code from NVIDIA NRD / RTX SDK; the related algorithms are implemented independently from published papers.

This project is not affiliated with ILLUSION / ILLGAMES, and the repository contains no game assets. Koikatsu Sunshine is an adult game, and some documents deal with rendering adult content.
