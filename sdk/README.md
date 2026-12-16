# sdk：给第三方插件的 SDK

这个目录是 KKS RT Bridge 对外的扩展接口：别的插件作者不改桥的源码，就能往它的材质系统里加规则包、自己的参数和代码阶段
（代码阶段是材质解析链上的一段代码，读材质的属性后给出某个参数的值）。规则引擎本身也在这里，桥和离线工具用的是同一份。

## 一眼看懂

| 问题 | 回答 |
|---|---|
| 产出什么 | `bin\KKS_RTBridge\KKSRT.Sdk.dll` 和它的文档 `KKSRT.Sdk.xml`（由仓库根的 `build.ps1` 编出）；C / C++ 一侧只有头文件，不产出库 |
| 谁用它 | 桥自己（`managed\Materials\` 引用它）、离线工具 `tools\materials\KKSRT.Tool`、第三方的 C# 插件和 C / C++ 插件 |
| 入口文件 | C#：`csharp\KKSRT.Sdk\Materials\MaterialSystem.cs`；C / C++：`cpp\include\kksrt\kksrt_material.h` |
| 从哪读起 | `docs\materials\插件开发.md`，然后照着 `examples\` 里的两个例子改 |
| 版本 | C# 接口 1.1（`MaterialSystem.ApiMajor` / `ApiMinor`）；C ABI 主版本 1。`docs\materials\插件开发.md` 的版本表仍写 1.0，以代码为准 |

## 四个子目录

| 目录 | 是什么 |
|---|---|
| `csharp\KKSRT.Sdk\` | C# SDK 的源码，没有 `.csproj`，由 `build.ps1` 直接编译。依赖 YamlDotNet（`third_party\YamlDotNet`，MIT）读 YAML |
| `cpp\include\kksrt\` | C / C++ 插件用的头文件 |
| `examples\` | 两个能直接构建的示例插件 |
| `schema\` | 规则文件的 JSON Schema（生成物） |

### csharp\KKSRT.Sdk

| 路径 | 负责什么 |
|---|---|
| `Materials\MaterialSystem.cs` | 对外的静态入口 `MaterialSystem`：`RegisterRulePack`、`RegisterStage`、`RegisterParam`、`Lookup`、`SetShaderGlobal`、`AddRenderModeListener`、`RequestCapture`；代码阶段的接口 `IMaterialStage`、`IResolveContext` 也在这个文件 |
| `Materials\Params.cs` | 参数表：每个参数的名字、类型、范围、单位、是否已生效。`docs\materials\参数表.md` 由它生成 |
| `Materials\Facts.cs` | 材质的「事实」`MaterialFacts`（材质名、着色器、类别等规则能读的信息）、层 `Layer`、解析结果 `ResolvedMaterial` |
| `Materials\Context.cs` | 皮肤配置的模型、游戏模式 `GameMode`、渲染质量 `RenderQuality`、监听接口 `IRenderModeListener` |
| `Materials\Engine\` | 规则引擎：`RuleSet`（合并多个包）、`Resolver`（解析）、`Conditions`、`Matchers`、`RuleLights`（规则加的灯）、`RuleShaderGlobals` |
| `Materials\RulePackModel.cs`、`RuleSchemas.cs`、`LiquidModels.cs` | 规则文件的数据模型；由模型生成 JSON Schema；液体与浸润配置的模型 |
| `Data\` | 通用的数据层：`Model`（类型、范围、必填检查，错误带「文件:行:列」）、`Json`、`Yaml`、`DataNode` |

### cpp\include\kksrt

| 文件 | 负责什么 |
|---|---|
| `kksrt_material.h` | C ABI（纯 C 的二进制接口）。文件开头的长注释是完整规则；结构体第一个字段是自身大小，新字段和新函数只加在末尾 |
| `kksrt_material.hpp` | 套在 C ABI 上的 C++17 头文件封装（只有头文件）。用法示例在文件开头的注释里 |

原生插件是一个名字以 `.kksrt.dll` 结尾的 DLL，导出函数 `kksrt_plugin_main`；桥在启动时从 `BepInEx\plugins` 下递归查找并加载
（宿主一侧的代码在 `managed\Materials\NativePlugins.cs`）。

### examples

| 示例 | 一句话 |
|---|---|
| `cpp-minimal\` | 最小的 C++ 原生插件：注册一个自己的参数、一个内联规则包和一个代码阶段，对画面没有任何影响。自带 `README.md` |
| `csharp-default-rules\` | C# 的 BepInEx 插件：把默认规则包（转成一个 JSON 文件 `default-rules.json`）从插件里注册一遍，并演示代码阶段和游戏模式监听 |

更多规则包的例子（不含代码）在 `docs\materials\examples\`。

### schema

`kksrt-rules-1.schema.json` 是规则文件格式的 JSON Schema，给编辑器做补全和检查用。它由 `RuleSchemas.cs` 生成，不要手改；
改了规则模型后用离线工具重新生成：`bin\tools\KKSRT.Tool.exe schema sdk\schema\kksrt-rules-1.schema.json`。

## 怎么构建

先构建桥（示例要引用 `bin\KKS_RTBridge\KKSRT.Sdk.dll`），再构建示例：

```
.\build.ps1
.\tools\materials\build_examples.ps1             # sdk\examples\ 下每个示例 → bin\examples\<示例名>\
.\tools\materials\build_examples.ps1 -Install    # 另外复制进 <测试副本>\BepInEx\plugins\KKSRT_Examples\（游戏要关着）
```

- `cpp-*` 文件夹用 MSVC 编成 `Example<名字>.kksrt.dll`（静态 CRT，不依赖额外运行库）；`csharp-*` 文件夹用 Roslyn 编成 `Example<名字>.dll`，
  `.cs` 旁边的 YAML / JSON 文件作为资源嵌进去。
- 需要 Visual Studio 2022；C# 示例还要引用游戏的程序集和 BepInEx，所以要有一份游戏。
- 新加示例：在 `examples\` 下建一个 `cpp-<名字>` 或 `csharp-<名字>` 文件夹，脚本会自动找到。

验证：装上示例后启动游戏，日志里有 `Materials: native plugin … loaded`；进地图按 Ctrl+Shift+I 打开材质检查器点一个表面，
能看到示例阶段写的值（`cpp-minimal\README.md` 里有具体的日志行和检查器显示）。

## 写插件前要知道的

- **不要把 `KKSRT.Sdk.dll` 复制进自己的插件文件夹。** 编译时引用、不随插件发布：进程里出现两份 SDK 时各有一套注册表，
  你注册的东西桥看不见。
- **兼容承诺。** 参数、事实、条件、键的名字一旦发布，含义和单位不变，只加不减；C# 只加成员不改签名；C ABI 只在末尾追加。
  改 SDK 时不能破坏这一条，细则在 `docs\materials\规范.md` 第 7 节。
- 注册与加载顺序无关：在自己插件的 `Awake` 里注册即可，桥建规则集时来取。

完整说明读 `docs\materials\插件开发.md`；这个领域的现状、设计理由和已知问题在 `docs\open\插件系统.md`。
