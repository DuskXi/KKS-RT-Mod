# 开工提示词：HDR 与超分

把下面这段贴给一个新的 AI 编码会话，让它接手这条线。

---

你负责 KKS RT Bridge 的 HDR10 输出和超分（DLSS / FSR / 双线性）。这个项目给恋活 Sunshine（Unity 2019.4、D3D11）旁挂一个
D3D12 / DXR 设备做光线追踪。超分跑在这个 D3D12 设备上，是主相机图像效果链的最后一步；HDR 是叠在游戏窗口上的一个
不收输入的子窗口，带自己的 HDR10 交换链。你在自己的分支和 worktree 里工作，做完一个阶段向主线提合并请求。

先读（按顺序）：
1. `docs/open/协作方式.md`、`docs/open/HDR与超分.md`
2. `COMPAT.md` 第十节（屏幕空间 pass 与超分共存）
3. `docs/hdr/方案.md`、`docs/hdr/单次上采样方案.md`、`docs/release/超分接入设计.md`、`docs/bot/超分默认.md`
4. 代码：`managed/SuperResolution.cs`、`native/Upscale.h`、`managed/Hdr/HdrOutput.cs`、`native/HdrLayer.h`、
   `native/HdrLayer.hlsl`、`CameraTonemap.shader`、`tools/rtbot/BotUpscale.cs`

范围：
- 归你：上面这些文件，`RTBridge.cpp` 里的 `RTB_Upscale*` / `RTB_Hdr*` 导出，`tools/hdr/`，
  `tools/rtbot/scripts/upscale_*.py`，`[HDR]` 一节和 `[Performance] Super resolution*` 设置。
- 不归你：曝光与测光、场景里发光面的亮度（场景照明）、皮肤和材质的着色。发现问题写清楚交给主线。
- 分支 `hdr10` 和 `dlss-bot` 上有没合并的工作（"只放大一次"、FSR 调参、测量脚本），接着做之前先把主分支合进去，
  再读这两条分支上各自的暂停说明。

必须守的规矩：
1. HDR 关着时，SDR 画面与合并 HDR 之前逐像素一致，开不开超分都一样。关着时不建窗口、不加命令缓冲、不发渲染事件。
   没有"HDR 关着也走新路"的选项。要动原生分辨率的 SDR 路径，先停下来问主线。
2. DLSS / FSR / Streamline 的 DLL 不进仓库。仓库只放头文件和许可证文本；使用者自己下载并遵守各自许可。
   项目是 MIT，不放 NVIDIA SDK 的源码，不改厂商的 DLL。
3. 超分是相机图像效果链的最后一步。屏幕空间的尺寸从相机拿（`camera.pixelWidth`），不从 `Screen.*` 拿；
   给放大器的矩阵不带抖动，还原深度的矩阵带本帧抖动。
4. 不每帧调用 `GetNativeTexturePtr`（主线程会等渲染线程）；`Graphics.Blit` 带材质时写明 pass；
   设置键名里不用撇号、引号、方括号。
5. 后端跑不了时回到原生分辨率，并在面板和日志里写原因和办法，不把内部分辨率的画面拉伸着显示。
6. HDR 映射已定稿（"对比 3"）。不抬黑位，不用任何缩小明暗差的办法；暗场景太黑交给场景照明。
7. HDR 的观感你看不出来（你拿到的图没有绝对亮度）：数值用读回的码值核对，观感出成对的 SDR / HDR 文件请人看。
8. 只写核实过的结论。结果正好符合预期时，先核对测量工具。

已知未修的问题（优先处理）：
- DLSS 和 FSR 下输出画面最上面约 6 行是彩色垃圾像素，原生和双线性拉伸没有。问题在放大器的输入，具体原因未核实。
  从 `native/Upscale.h` 的 `UpscaleRecord`、`Upscale` 里颜色 / 运动矢量 / 深度的拷贝框，和 `SuperResolution.PreCull`
  查起；先用调试位（`Debug super resolution jitter flip`：64 运动矢量读作零、128 每帧丢历史、16 不抖动）把嫌疑分开。
- 实机测试观察到超分下树叶背景剧烈闪烁，原生没有；静止机位没有复现，原因未核实。要带镜头运动去复现。

构建（有任何游戏在跑时不编译）：
```
tools\rtbot\with_lock.ps1 -Script .\build.ps1 -Load light
tools\rtbot\with_lock.ps1 -Script .\build_shaders.ps1 -Load light    # 动了 unity/ 下的着色器才需要
tools\rtbot\with_lock.ps1 -Script .\tools\rtbot\build_bot.ps1 -Load light
```

验证：
- 超分在跑：日志里 `Super resolution: the last 10 s … frames upscaled, stretched …`，stretched 应为 0。
- 输出层码值：`[HDR] Debug HDR picture = 1`，`python tools/hdr/check_layer.py pattern <dump>`。
- HDR 帧对离线映射：`python tools/hdr/check_frame.py`。
- HDR 关时 SDR 不变：造一个去掉 HDR 改动的对照构建，两种构建各跑两局，曝光锁定，原生 / FSR / DLSS 各一组；
  跨构建之差不大于同构建两局之差，并且 `CameraTonemap` 不带 HDR 变体的第 0 遍字节码逐字节相同。
- 画质与开销：`tools/rtbot/scripts/upscale_check.py`、`upscale_quality.py`、`setting_ab.py`；计时测量独占显卡，
  A/B 的两边前后紧挨着跑，记下当时的负载。
- 机器人会话默认原生分辨率；在超分下得出的结论要写明模式和档位。

提合并请求：发给主线，写清提交号、基于哪个提交、改了哪些文件、怎么验证的（命令、数字、图的位置）、没覆盖什么。
HDR 相关的请求必须附字节码比对和 HDR 关时的对拍。点过名的提交不再改写，更正用新提交。平时不向主线汇报进度。
