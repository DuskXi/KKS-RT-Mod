---
hide:
  - navigation
---

# KKS RT Bridge

<p class="kks-lead">
给恋活 Sunshine（Koikatsu Sunshine，Unity 2019.4、D3D11）加上硬件光线追踪的 BepInEx mod，以及建在它上面的一整套渲染改造：
游戏跑在 D3D11 上，插件在同一张显卡上另开一个 D3D12 设备做 DXR 光追，两边用共享贴图交换结果，再用自己的统一着色器接管人物和场景的着色。
</p>

重点是两件事：**实时光线追踪**（直接光、间接光、反射、空气光）和**皮肤光学**（光在皮肤里的散射、吸收和表面反射）。其余部分围绕它们展开。

!!! note "状态"
    开发中的测试版。给玩家的压缩包放在 GitHub 仓库的 Releases 页（那里还没有文件，就是还没有发布）。这个站点是项目的文档：代码怎么组织、每个领域做到了哪一步、接手要知道什么。
    只在 RTX 4090 / Windows 11 上开发和测试过，需要支持 DXR 的显卡。

## 从哪里开始

<div class="kks-cards">
<a href="玩家指南/"><strong>玩家指南</strong><span>给只想装上就玩的玩家：电脑要求、安装、设置面板、超分、常用画面设置、出问题怎么查。不需要懂技术。</span></a>
<a href="玩家指南/接管哪些着色器/"><strong>会自动接管哪些着色器</strong><span>支持的着色器名单，怎么用一份“协议”认出没见过的着色器，以及为什么要换掉而不保留原来的风格。</span></a>
<a href="上手/"><strong>上手</strong><span>要装什么、怎么编译、怎么配置自己机器的路径、怎么验证桥接链路可用。</span></a>
<a href="open/"><strong>领域指南</strong><span>十一个领域各一页：是什么、现状、代码地图、约束和坑。想接手某一块，从这里读。</span></a>
<a href="插件开发/"><strong>插件开发</strong><span>不改、不编译本 mod 的扩展：规则包、C# 与 C/C++ 插件、自定义着色器的接入，以及能做和不能做的边界。</span></a>
<a href="代码导览/"><strong>代码导览</strong><span>每个目录是什么、入口在哪、从哪读起；原生桥和插件两个大文件的分块导览。</span></a>
<a href="设计文档/"><strong>设计文档</strong><span>按专题归类的方案、调研、测量报告和使用手册，是各领域指南背后的细节。</span></a>
<a href="提示词/"><strong>提示词</strong><span>给 AI 协作者的开工提示词，每个领域一份，直接贴进新会话就能接着干。</span></a>
<a href="工作记录/"><strong>工作记录</strong><span>重写过的项目历程：按时间的阶段史，和每条工作线从开到现在的经过。</span></a>
<a href="ARCHITECTURE/"><strong>架构与约定</strong><span>结构、每帧数据流、单位与曝光约定、调试视图。读代码前先看这一页。</span></a>
</div>

## 十一个领域

| 领域 | 内容 |
|---|---|
| [光照与光追核心](open/光照与光追核心.md) | D3D11↔D3D12 桥、加速结构、灯具识别与多灯、间接光、空气光、眼睛适应式曝光 |
| [着色器与风格](open/着色器与风格.md) | 统一着色器；二次元 / 写实 / 拟真三种渲染风格 |
| [皮肤](open/皮肤.md) | 次表面散射、油层、肤色规则、血色与血管 |
| [软组织与黏膜](open/私处与乳房.md) | 皮肤光学的一个分支：不同组织各自的散射参数、表面微起伏与体毛几何 |
| [液体](open/液体.md) | 自研液体模拟（Rust + D3D12）、液体物性、液体表面着色；凝胶类液体的神经网络求解器（RTMPM）仍在早期阶段 |
| [材质](open/材质.md) | 衣服、头发、场景物体的接管；人物卡兼容 |
| [插件系统](open/插件系统.md) | 规则包、SDK（C++ / C#）、设置分层、控制面板 |
| [独立渲染器](open/独立渲染器.md) | 把游戏当资产加载器：多实例、快速加载、少占内存 |
| [bot 与测试工具](open/bot与测试工具.md) | 游戏内脚本化渲染、Python API、调度、观感基准集 |
| [HDR 与超分](open/HDR与超分.md) | HDR10 输出；DLSS / FSR 接入 |
| [性能与显存](open/性能与显存.md) | 显存账本、贴图压缩、卡死转储 |

## 仓库目录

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

## 许可证

MIT。第三方内容及其许可证见仓库根的 `THIRD_PARTY.md`。本项目不含 NVIDIA NRD / RTX SDK 的源码，相关算法按公开论文自行实现。

本项目与 ILLUSION / ILLGAMES 无关，仓库里不含任何游戏资产。恋活 Sunshine 是成人向游戏，部分文档涉及成人内容的渲染。
