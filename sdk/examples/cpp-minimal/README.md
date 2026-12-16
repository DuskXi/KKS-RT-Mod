# C++ 最小示例插件（cpp-minimal）

给 KKS RT Bridge 材质系统写 **C / C++ 原生插件** 的最小例子。它演示插件能做的三件事，而且**对画面没有任何影响**
（渲染器不读它写的任何东西，装上前后画面逐像素一致）：

1. 注册自己的参数 `example.visited`（数字 0…1，状态 reserved：只存储、只在检查器里显示）；
2. 注册一个内联的规则包：唯一的一条规则只匹配一个游戏里不存在的材质名，而且不写任何参数；
3. 注册一个 stage（order 300，在内置的素材读取之后运行）：对 `kind == "map"` 的材质在 **estimate 层**
   设 `example.visited = 1`，第一次运行时在日志里写一行。

## 编译

需要 Visual Studio 2022（C++ 桌面开发）。在仓库根目录：

```powershell
.\tools\materials\build_examples.ps1
```

输出 `bin\examples\cpp-minimal\ExampleMinimal.kksrt.dll`。手动编译的等价命令（x64 Native Tools 命令行里）：

```bat
cl /nologo /std:c++17 /O2 /MT /EHsc /W4 /WX /permissive- /utf-8 /I sdk\cpp\include ^
   sdk\examples\cpp-minimal\minimal_plugin.cpp /LD /Fe:ExampleMinimal.kksrt.dll
```

`/MT`（静态 CRT）让 DLL 不依赖额外的运行库。用 `dumpbin /exports ExampleMinimal.kksrt.dll` 应该看到未修饰的
`kksrt_plugin_main`。

## 安装

把 `*.kksrt.dll` 放进游戏的 `BepInEx\plugins\` 下任意子文件夹（例如 `BepInEx\plugins\MyPlugin\`）。桥在启动时
（配置 `[Materials] Native plugins` 开着时）递归查找 `*.kksrt.dll` 并加载。日志里会有：

```
Materials: native plugin example.minimal: loading (C ABI 1.0, bridge ...)
Materials: native plugin example.minimal: first map material seen: '...'
```

进地图后按 Ctrl+Shift+I 点一个表面，检查器里能看到 `example.visited = 1 (estimate · stage example.minimal.visit · ...)`。

## 接口要点（详见 `sdk/cpp/include/kksrt/kksrt_material.h` 开头的说明）

- **入口**：DLL 导出 `int32_t kksrt_plugin_main(const KKSRT_Host* host, KKSRT_PluginInfo* info)`，返回 0 表示加载成功。
  返回非 0、`api_major` 不是 1、或者抛异常，桥会跳过这个插件，并丢掉它在入口里注册的规则包和 stage。
  C++ 里用 `kksrt::plugin_main(host, info, {id, name, version}, init)`，它会填 `info`、检查版本、捕获异常。
- **只追加，不修改**：每个结构体第一个字段是 `struct_size`。新版桥只会在末尾加函数 / 字段，老插件永远能加载。
  调用 1.0 之后才有的函数前先检查：`KKSRT_HOST_HAS(host, 函数名)`（C++ 包装已经替你检查）。
- **字符串**：一律 UTF-8。宿主返回的字符串归宿主所有，**不要 free**；回调里拿到的只在这次回调返回前有效
  （C++ 里是 `std::string_view`，要留着就复制成 `std::string`）。你传进去的字符串宿主只在调用期间读。
- **参数按名字读写**：`ctx.set("roughness", 0.4, kksrt::Layer::Estimate)`、`ctx.get<double>("metallic")`。
  参数表（名字、类型、范围、单位、版本、说明）用 `host.param("roughness")` / `param_count` + `param_info` 查。
  `kksrt::Params` 是当前生效参数的“类 Pydantic”结构：`std::optional` 字段，`validate(host)` 按参数表检查类型 /
  范围 / 枚举值，`apply(ctx, layer)` 只写出设置了的字段。
- **层**：值写在哪一层决定它能不能赢（`Fallback 0 < Learned 10 < Estimate 20 < Default 40 < Asset 60 < Set 80 <
  AssetExplicit 90 < Material 100 < Force 110`）。估算类插件写 Estimate 层：素材自带的值、规则包、玩家的设置都能盖过它。
- **stage**：`applies(const Facts&)` 是便宜的过滤（只能读 facts），`resolve(Context&)` 里读属性、读已有值、写值。
  通过 `ctx.property("_Glossiness")` 读的材质属性会被登记为依赖，属性变了材质会重新解析。材质不是每帧解析，
  而是第一次见到、以及规则 / 属性 / facts 变化时。
- **线程**：回调在游戏主线程上一个一个地调用。`ctx` 只在本次回调、本线程内有效，存下来以后再用会得到
  `KKSRT_E_STATE`。
- **不要让异常、longjmp、panic 穿过 ABI**。C++ 包装在入口和每个回调外面都包了 `try/catch` 并写日志。
- **崩溃无法拦截**：插件里的访问冲突会让游戏崩溃。桥能拦住的是托管侧的异常、错误参数和过期的 `ctx`。

## 写对画面有影响的插件之前

这个示例故意只写自己前缀的参数。真正修改 `roughness` / `metallic` 等参数的插件，请用渲染机器人对比装前装后的画面，
并在检查器里确认值来自你预期的层。
