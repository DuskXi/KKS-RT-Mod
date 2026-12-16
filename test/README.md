# test：不启动游戏的测试

这里的测试都不需要游戏和 Unity。只有 `BridgeTest.cpp` 由仓库根的 `build.ps1` 自动编译（发布构建除外）；其余的要按各自文件头的命令手动编译或运行。液体宿主的测试不在这里，见 `native/rust/README.md`。

| 文件 | 测什么 | 怎么跑 | 通过是什么样 |
|---|---|---|---|
| `BridgeTest.cpp` | 原生桥 `KKS_RTBridgeNative.dll` 的端到端测试。程序扮演 Unity：自己建 D3D11 设备，把一张纹理交给桥，按渲染线程的方式发事件（初始化、帧、关闭），把共享贴图读回 CPU 检查像素。覆盖测试三角形、网格与光追阴影、非法索引被拒绝、镂空、遮蔽、间接光、GPU 蒙皮、反射、探针体、关闭后重新初始化等，输出里每项带编号 | `build.ps1` 编出 `bin/test/BridgeTest.exe` 后：`bin/test/BridgeTest.exe bin/KKS_RTBridge/KKS_RTBridgeNative.dll` | 带判定的编号行都以 `-> ok` 结尾（没有 `FAIL`）；最后一行以 `PASS:` 开头；退出码 0。退出码 1 表示某项检查失败；2 表示测试没能开始（例如 DLL 加载失败或缺少导出） |
| `BridgeTest.cpp` 的 `--image` 模式 | 卡片图片解码器（`native/ImageDecode.h`）：逐张与参考像素比较，再多线程重复解码检查结果一致 | 先用 `image_cases.py` 生成用例，再 `bin/test/BridgeTest.exe <DLL> --image obj/image_cases [线程数] [重复次数]` | 每张图一行 `ok`；最后 `== <N> images checked, 0 failed`；退出码 0 |
| `BridgeTest.cpp` 的 `--bc7` 模式 | BC7 贴图压缩（`native/TexCompress.h`、`native/Bc7.hlsl`）：压缩一张 RGBA8 原始数据，再解码写回文件，供外部比较 | `bin/test/BridgeTest.exe <DLL> --bc7 <输入.rgba> <宽> <高> <输出.rgba> [候选数] [mip]` | 打印一行 `bc7 … encoded 1, failed 0 …`；退出码 0。画质要自己拿输出文件和输入比较 |
| `image_cases.py` | 不是测试本身，是 `--image` 模式的用例生成器：各种 PNG（位深、调色板、隔行、每种行滤波）、JPEG，以及解码器必须拒绝的图（WebP、CMYK JPEG、带色键的 PNG、损坏文件）。每张图旁边写参考像素 `.ref` 或期望的拒绝结果 `.expect` | `python test/image_cases.py obj/image_cases`（需要 `numpy` 和 `Pillow`） | 打印 `cases in <目录> <用例数>` |
| `OmmBakerTest.cpp` | 不透明度微图（OMM，把镂空三角形预先分成透明 / 不透明 / 未知的小三角形）烘焙器 `native/Omm.h` 的工作线程池：合成的镂空网格和 alpha 贴图，线程池烘焙的结果必须与单线程逐个烘焙逐字节相同 | 在 x64 开发者命令行、仓库根目录下，按文件头注释里的 `cl` 命令编译并运行，产物 `obj/OmmBakerTest.exe` | 打印作业数和两种方式的耗时，`0 results differ`，最后一行 `OK`；退出码 0 |
| `LargeShapeProbeTest.cs` | `managed/Geometry/LargeShapeProbe.cs`（判断大网格是否属于房间的规则）在人造形状上的答案；这些形状在游戏地图里没有对应物，所以单独测 | 按文件头注释：`csc /nologo /out:obj\LargeShapeProbeTest.exe managed\Geometry\LargeShapeProbe.cs test\LargeShapeProbeTest.cs`，再运行产物 | 每个形状一行 `ok`；最后一行 `all <N> as expected`；退出码 0 |
| `DlssRuntimeVerifyTest.cs`、`run_dlss_verify_test.ps1` | 面板下载的 DLSS 运行库在安装前的校验（`managed/Ui/DlssRuntimeFile.cs`：大小、SHA-256、Authenticode 签名、签名者）在三种输入上的答案：正确的 `nvngx_dlss.dll`、另一个版本的 NVIDIA 签名文件、改了一个字节的副本（放在系统临时目录，测完删除） | `powershell -File test\run_dlss_verify_test.ps1 [-Genuine <文件> -Other <文件>]`；不带参数时用检出目录旁 `sdk_downloads\` 里 Streamline 2.14.16 的 `bin\x64\nvngx_dlss.dll` 和 `bin\x64\development\nvngx_dlss.dll` | 三行都以 `ok` 开头（第一行 `Passed`，后两行是拒绝的那一项）；最后一行 `all 3 as expected`；退出码 0 |

## 补充

- `BridgeTest.exe` 默认用硬件显卡，需要支持 DXR（DirectX 的光线追踪接口）。设置环境变量 `KKS_BRIDGETEST_WARP=1` 时改用 WARP（Direct3D 的 CPU 软件实现），不占用显卡。
- `BridgeTest.exe` 的第二个参数如果不是 `--image` 或 `--bc7`，会被当作一个文件夹，测试把角标的帧序列和场景画面存成图片放进去，供人工查看。
- 不带 DLL 路径时，程序加载当前目录下的 `KKS_RTBridgeNative.dll`。

## 未核实

- 写本页时没有实际编译或运行这些测试；命令和输出格式取自各文件的注释和源码里的输出语句。
- `OmmBakerTest.cpp` 和 `LargeShapeProbeTest.cs` 不在 `build.ps1` 的构建步骤里，它们与当前代码是否仍然一致未核实。
