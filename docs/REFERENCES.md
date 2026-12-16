# 参考文献（KKS RT Bridge 用到的学术方法）

插件计划以 MIT 协议发布：不含 NVIDIA RTX SDK（NRD、RTXDI、SHaRC 等）的代码。下列方法都是按论文 / 公开演讲自己实现的，
这里注明出处（作者、年份、题目、在哪里用）。新用到一种方法就在这里加一行，代码注释里也写上作者和年份。
各方法的专利状况没有调研过。

## 光线追踪的采样与复用

| 方法 | 出处 | 用在 |
|---|---|---|
| 重采样重要性采样（RIS） | Talbot, Cline, Egbert. *Importance Resampling for Global Illumination.* EGSR 2005 | 间接光候选的挑选、发光面直射（EmitterDirect） |
| ReSTIR（时空蓄水池复用） | Bitterli, Wyman, Pharr, Shirley, Lefohn, Jarosz. *Spatiotemporal Reservoir Resampling for Real-Time Ray Tracing with Dynamic Direct Lighting.* ACM TOG 39(4), SIGGRAPH 2020 | 蓄水池的合并与 1/M 权重（被阴影挡住、权重为 0 的蓄水池照样计入候选数：0.10.53 DI 时间复用的修正）；0.10.53 起第 4 盏以后的灯和发光面的直射（ReSTIR DI：DIInitial、ManySpatialRayGen，含可见性复用 §4.3） |
| 广义重采样重要性采样（GRIS） | Lin, Kettunen, Bitterli, Pantaleoni, Yuksel, Wyman. *Generalized Resampled Importance Sampling: Foundations of ReSTIR.* ACM TOG 41(4), SIGGRAPH 2022 | 0.10.53：灯和发光面两类候选按各自的 1/M × 目标 / 概率合在一个蓄水池里 |
| ReSTIR GI | Ouyang, Liu, Kettunen, Pharr, Pantaleoni. *ReSTIR GI: Path Resampling for Real-Time Path Tracing.* CGF 40(8), HPG 2021 | 间接光（0.10.15 起；ReSTIRCandidates、GISpatialRayGen，雅可比按其式 11） |
| GGX 可见法线采样 | Heitz. *Sampling the GGX Distribution of Visible Normals.* JCGT 7(4), 2018 | 反射光线、参考路径追踪 |
| 参与介质的等角采样 | Kulla, Fajardo. *Importance Sampling Techniques for Path Tracing in Participating Media.* CGF 31(4), EGSR 2012 | 灯在空气里的光（0.10.41，FogRayGen） |

## 多次反弹的缓存

| 方法 | 出处 | 用在 |
|---|---|---|
| DDGI（探针体积） | Majercik, Guertin, Nowrouzezahrai, McGuire. *Dynamic Diffuse Global Illumination with Ray-Traced Irradiance Fields.* JCGT 8(2), 2019 | 探针体积（0.9.2 起），0.10.32 起从第三次反弹接管 |
| 哈希网格的世界空间缓存（路径空间滤波） | Binder, Fricke, Keller. *Massively Parallel Path Space Filtering.* arXiv:1902.05942, 2019（MCQMC 2020） | 0.10.54 试做后撤下（第二次反弹的落点从缓存取之后的反弹，代替探针）：民宿 / 大厅 / 卧室对参考没有改善、树叶更暗；补丁留在 docs/experiments/radiance_cache_0.10.54.patch |
| DDGI 生产版的取样偏移 | Majercik, Marrs, Spjut, McGuire. *Scaling Probe-Based Real-Time Dynamic Global Illumination for Production.* JCGT 10(2), 2021 | 0.10.51：取样点沿法线 + 朝观察者偏移（ProbeIrradianceCover） |

## 降噪与重建

| 方法 | 出处 | 用在 |
|---|---|---|
| à-trous 小波滤波 | Dammertz, Sewtz, Hanika, Lensch. *Edge-Avoiding À-Trous Wavelet Transform for Fast Global Illumination Filtering.* HPG 2010 | 间接光 / 遮蔽的三遍空间滤波（0.8.2） |
| SVGF（时间累积 + 方差 + à-trous） | Schied et al. *Spatiotemporal Variance-Guided Filtering: Real-Time Reconstruction for Path-Traced Global Illumination.* HPG 2017 | 时间历史与空间滤波的结构；0.10.39 按稀疏度放宽 |
| 时间重投影的邻域钳制 | Salvi. *An Excursion in Temporal Supersampling.* GDC 2016 | 各历史的 3 × 3 / 5 × 5 钳制、反射的方差裁剪（0.10.23） |
| 按历史长度加宽（history fix） | Zhdan. *Fast Denoising with Self-Stabilizing Recurrent Blurs.* GDC 2020；Zhdan. *ReBLUR: A Hierarchical Recurrent Denoiser.* Ray Tracing Gems II, 2021 | 历史短的纹素末遍加宽（0.10.42）；只按公开的思路，不看、不抄 NRD 源码 |
| 光传输的频域分析 | Durand, Holzschuch, Soler, Chan, Sillion. *A Frequency Analysis of Light Transport.* SIGGRAPH 2005 | 按命中距离 / 粗糙度定滤波宽度的依据 |
| 5D 协方差追踪 | Belcour, Soler, Subr, Holzschuch, Durand. *5D Covariance Tracing for Efficient Defocus and Motion Blur.* ACM TOG 32(3), 2013 | 同上（只用其结论，不逐光线传播协方差矩阵） |
| 轴对齐滤波（软阴影） | Mehta, Wang, Ramamoorthi. *Axis-Aligned Filtering for Interactive Sampled Soft Shadows.* SIGGRAPH Asia 2012 | 计划：阴影按遮挡距离滤波 |
| 轴对齐滤波（漫反射间接光） | Mehta, Wang, Ramamoorthi, Durand. *Axis-Aligned Filtering for Interactive Physically-Based Diffuse Indirect Lighting.* SIGGRAPH 2013 | 0.10.47：间接光的滤波宽度按到最近几何的距离（以遮蔽为代理：遮蔽半径内无几何的开阔处，滤波可伸到半径的四分之一，AOFilter4RayGen） |

## 着色模型

| 方法 | 出处 | 用在 |
|---|---|---|
| GGX 微表面分布 | Walter, Marschner, Li, Torrance. *Microfacet Models for Refraction through Rough Surfaces.* EGSR 2007 | 高光、反射、参考路径追踪 |
| Schlick 菲涅尔 | Schlick. *An Inexpensive BRDF Model for Physically-based Rendering.* CGF 13(3), 1994 | 全部镜面项 |
| 分割求和环境 BRDF 及其解析拟合 | Karis. *Real Shading in Unreal Engine 4.* SIGGRAPH 2013 course；Karis. *Physically Based Shading on Mobile.* 2014 | 房间环境镜面（0.10.45，EnvAB）、清漆层；球形光源按张角加宽粗糙度的思路（0.10.53 第 4 盏以后 / 发光面的高光） |
| von Mises-Fisher 分布的集中度估计 | Banerjee, Dhillon, Ghosh, Sra. *Clustering on the Unit Hypersphere using von Mises-Fisher Distributions.* JMLR 6, 2005 | 0.10.53：由光的平均方向长度 r 估 κ ≈ r (3 − r²) / (1 − r²)，GGX 粗糙度按 α′² = α² + 1/κ 加宽（RoomStandard） |
| 多次散射补偿 | Fdez-Agüera. *A Multiple-Scattering Microfacet Model for Real-Time Image-Based Lighting.* JCGT 8(1), 2019 | 粗糙金属（0.10.0） |
| 反射的主方向 | Lagarde, de Rousiers. *Moving Frostbite to Physically Based Rendering 3.0.* SIGGRAPH 2014 course | 粗糙表面反射的周围光（0.9.61） |
| 布料光泽（Charlie 分布） | Estevez, Kulla. *Production Friendly Microfacet Sheen BRDF.* Sony Pictures Imageworks, 2017 | 布料（0.10.0：房间布艺；0.10.59：人物衣服的纤维光泽，KKSU_ClothSheen） |
| 头发纤维的光散射（R / TT / TRT） | Marschner, Jensen, Cammarano, Worley, Hanrahan. *Light Scattering from Human Hair Fibers.* ACM TOG 22(3), SIGGRAPH 2003 | 0.10.58：头发的高光（KKSU_HairSpecular：三个波瓣、按角质层倾角错开、纵向高斯） |
| 头发散射的实时近似 | Karis. *Physically Based Hair Shading in Unreal.* SIGGRAPH 2016 course（演讲公开内容） | 0.10.58：方位项和 TT / TRT 透射的近似式（照演讲里的公式自己写，不看、不抄引擎源码） |
| 发丝方向按缕错开（shifted tangents） | Scheuermann. *Practical Real-Time Hair Rendering and Shading.* SIGGRAPH 2004 sketch（ATI） | 0.10.58：程序化发丝里每缕、每根发丝角度略不同，高光碎成一缕一缕（KKSUHairStrands.cginc） |
| 布料可见性项 | Neubelt, Pettineo. *Crafting a Next-Gen Material Pipeline for The Order: 1886.* SIGGRAPH 2013 course | 布料（0.10.0；0.10.59 人物衣服同一项） |

## 阴影

| 方法 | 出处 | 用在 |
|---|---|---|
| 明暗交界偏移 | Hanika. *Hacking the Shadow Terminator.* Ray Tracing Gems II, 2021 | 0.10.48：人物像素的阴影光线起点挪到顶点法线描述的平滑曲面上（TerminatorOffset，ShadowRayGen） |

## 计划中

| 方法 | 出处 | 用途 |
|---|---|---|
| A-SVGF（时间梯度） | Schied, Peters, Dachsbacher. *Gradient Estimation for Real-Time Adaptive Temporal Filtering.* HPG 2018 | 光照变化时的历史快速响应 |

## 皮肤（皮肤线，skin-system 分支）

皮肤线只引用计算机图形学的论文（2026-11-02 定）。用到的人体实测数据（静脉的深度和管径、毛囊和可见毛孔的密度与大小、
手背静脉的分型）照用，在规则包里注明“实测”，不列医学 / 皮肤科文献。

| 方法 | 出处 | 用在 |
|---|---|---|
| 归一化扩散剖面 | Christensen, Burley. *Approximate Reflectance Profiles for Efficient Subsurface Scattering.* Pixar Technical Memo 15-04, 2015 | 屏幕空间次表面散射的核与形状距离 d = ℓ / s(A)（KKSUSkin.cginc、SkinScattering.cs） |
| 屏幕空间次表面散射 | Jimenez, Zsolnai, Jarabo, Freude, Auzinger, Wu, von der Pahlen, Wimmer, Gutierrez. *Separable Subsurface Scattering.* CGF 34(6), 2015 | 做法：皮肤光照先画一遍、按深度做两遍扩散再由皮肤通道取用 |
| 偶极子模型与实测皮肤系数 | Jensen, Marschner, Levoy, Hanrahan. *A Practical Model for Subsurface Light Transport.* SIGGRAPH 2001 | skin1 的 σa、σs′（规则包 skin.default 的吸收 / 散射）；扩散长度（透光、静脉按深度的衰减）；漫反射菲涅尔反射率的拟合（外推边界的 A，折射率 1.4 → 3.25） |
| 多层 / 薄层光扩散 | Donner, Jensen. *Light Diffusion in Multi-Layered Translucent Materials.* ACM TOG 24(3), SIGGRAPH 2005 | 薄处透光的平板扩散（SkinTransmissionRayGen，外推边界 zb = 2AD） |
| 人脸分区的反射测量 | Weyrich, Matusik, Pfister, Bickel, Donner, Tu, McAndless, Lee, Ngan, Jensen, Gross. *Analysis of Human Faces using a Measurement-Based Skin Reflectance Model.* ACM TOG 25(3), SIGGRAPH 2006 | 脸颊 / T 区的光滑度（0.40 / 0.47） |
| 皮肤镜面 | Kelemen, Szirmay-Kalos. *A Microfacet Based Coupled Specular-Matte BRDF Model with Importance Sampling.* Eurographics 2001 short papers；d'Eon, Luebke. *Advanced Techniques for Realistic Real-Time Skin Rendering.* GPU Gems 3, 2007 | 双层镜面（两层 GGX 按 0.85 / 0.15 混合，引擎里常见的做法），F0 0.028 |
| 绒毛光泽（Charlie 分布） | Estevez, Kulla 2017（见“着色模型”） | 皮肤的桃子绒毛 |
| 几何高光抗锯齿 | Kaplanyan, Hill, Patney, Lefohn. *Filtering Distributions of Normals for Shading Antialiasing.* HPG 2016；Tokuyoshi, Kaplanyan. *Improved Geometric Specular Antialiasing.* I3D 2019 | 皮肤高光的粗糙度按像素内法线的屏幕导数加宽：α² + min(2σ², 0.18)（KKSU_SkinSpecularAA） |
| 皮肤剖面（三层） | d'Eon, Luebke 2007（同上）；Donner, Jensen 2005（同上） | 六个高斯之和的皮肤漫射剖面，Burley 的 d 按它拟合（规则包 skin.default 的 radius） |
| 无切线的凹凸（表面梯度） | Mikkelsen. *Bump Mapping Unparametrized Surfaces on the GPU.* Technical report, 2010 | 乳头类型贴图画出的凹凸、皮肤上液层的起伏变成法线：位置和贴图坐标的屏幕导数（KKSU_BumpByGradient） |
| 散射吸收层（Kubelka-Munk） | Haase, Meyer. *Modeling Pigmented Materials for Realistic Image Synthesis.* ACM TOG 11(4), 1992 | 皮肤上的体液按有厚度的乳白层盖在皮肤上：R + T²Rg / (1 − R Rg)（KKSU_LiquidLayerAlbedo） |
| 预积分皮肤（计划：低显存档的退路） | Penner, Borshukov. *Pre-Integrated Skin Shading.* GPU Pro 2, 2011 | 低档关掉散射预通道时，按曲率和 N·L 查一张小表代替屏幕空间扩散（docs/skin/显存.md L7，未做） |
| 体素遍历 | Amanatides, Woo. *A Fast Voxel Traversal Algorithm for Ray Tracing.* Eurographics 1987 | 黏膜定位的开阔度射线只看沿途的格子（SkinBodyMask.cs TriangleGrid，docs/skin/黏膜.md 第 3 节） |
| 射线与三角形求交 | Möller, Trumbore. *Fast, Minimum Storage Ray-Triangle Intersection.* Journal of Graphics Tools 2(1), 1997 | 同上，开阔度射线对网格自己求交 |
| 湿材质 | Jensen, Legakis, Dorsey. *Rendering of Wet Materials.* Rendering Techniques '99 (EGWR), 1999 | 黏膜和唇上的唾液膜：水膜只在掠射角有釉面感、不让光滑组织变暗；变暗、发白是干燥角质里的空气（docs/skin/黏膜.md 6.2） |
| 人脸分区的反射测量（唇） | Weyrich et al. 2006（同上） | 唇红干时的粗糙度约同脸颊、高光强度约 1.4 倍：组织瓣光滑度 0.47、F0 0.04（KKSU_SkinSmoothness、KKSU_SkinF0） |
| 动态面部血色（计划） | Jimenez, Scully, Barbosa, Donner, Alvarez, Vieira, Matts, Orvalho, Gutierrez, Weyrich. *A Practical Appearance Model for Dynamic Facial Color.* ACM TOG 29(6), SIGGRAPH Asia 2010 | 唇和黏膜充血时血量升高、血氧降低（docs/skin/黏膜.md 第 7 节，未做） |

毛孔开口直径、绒毛倍数、皮脂、各部位静脉可见度、手背和足背静脉的深度、手背分型的权重是估计，规则包里标“估计”。
皮肤线没有用任何 SDK 的代码。

## 随 mod 发布的第三方代码

我们的 mod 按 MIT 发布。下面这些代码静态链进 `KKS_RTBridgeNative.dll`，声明全文在 `native/rust/THIRD_PARTY_NOTICES.txt`
（`build.ps1` 复制到 `bin\KKS_RTBridge\`，随 DLL 安装）。双许可的都按 MIT 用。编译期工具（dxc、Rust 编译器、windows-rs 的过程宏
syn / quote 等）不进 DLL，不在此列。

| 代码 | 版本 | 许可 | 版权 | 用在 |
|---|---|---|---|---|
| Rust 标准库（core、alloc、std、panic_unwind、std_detect、compiler_builtins） | Rust 1.97.1 | MIT OR Apache-2.0；`core` 的 Unicode 数据为 Unicode-3.0 | The Rust Project Developers 等（工具链 `share/doc/rust/COPYRIGHT-library.html`） | 液体线宿主 `native/rust/kks_liquid` |
| hashbrown（标准库用） | 0.17.1 | MIT OR Apache-2.0 | 2016 Amanieu d'Antras | 同上 |
| rustc-demangle（标准库用） | 0.1.27 | MIT OR Apache-2.0 | 2014 Alex Crichton | 同上 |
| windows-rs：windows、windows-core、windows-result、windows-strings、windows-link | 0.62.2 | MIT OR Apache-2.0 | Microsoft Corporation | 同上（D3D12 / D3D11 / DXGI 绑定） |
| YamlDotNet | 18.1.0 | MIT | Antoine Aubry and contributors | 材质线的 `KKSRT.Sdk.dll` 读规则包（托管，不在原生 DLL 里）；许可文本随 DLL 发布为 `YamlDotNet.LICENSE.txt`（build.ps1 从 `third_party\YamlDotNet\LICENSE.txt` 复制） |

哪些包真的链进去了，是对 `obj/rust/release/kks_liquid.lib` 的符号逐个查出来的（标准库 Cargo.lock 里的 gimli、addr2line、miniz_oxide、
memchr 等只在非 MSVC 目标上用，没有链进来）。

## 液体（液体线，liquid-system 分支）

桥的 GPU 粒子液体（`native/Liquid.hlsl`、`native/rust/kks_liquid/`（Rust 宿主）、`managed/Liquid/`，设计见 `docs/liquid/设计.md`）。全部按论文自己实现，
没有用 NVIDIA FleX / PhysX 或其它受限代码。“计划”一栏是设计里写了、P0 还没实现的。规则包里的液体和表面数值有实测的标“实测”。

| 方法 | 出处 | 用在 |
|---|---|---|
| Position Based Fluids | Macklin, Müller. *Position Based Fluids.* ACM TOG 32(4), SIGGRAPH 2013 | 密度约束、λ 与位置修正（LiquidLambda / LiquidDelta）；这里改成按质量加权（不同密度的液体可以混合）、约束单边（只推开） |
| 子步胜过迭代 | Macklin, Storey, Lu, Terdiman, Chentanez, Jeschke, Müller. *Small Steps in Physics Simulation.* SCA 2019 | 缺省 480 Hz、档位先减迭代不减子步频率（解算后端对比实验在 CPU 上的静水、溃坝结果与之一致） |
| 边界密度 | Koschier, Bender. *Density Maps for Improved SPH Boundary Handling.* SCA 2017 | 固体表面按到它的距离计入粒子密度（LiquidWalls、BoundaryDensity）；这里是平面半空间上 poly6 的解析积分，距离来自 RayQuery，不预先算场 |
| 统一粒子框架的做法 | Macklin, Müller, Chentanez, Kim. *Unified Particle Physics for Real-Time Applications.* ACM TOG 33(4), SIGGRAPH 2014 | 每个子步一次邻域、迭代内 Jacobi 式更新、粒子排序（只参考论文的做法，不用 FleX 代码） |
| SPH 核函数 | Müller, Charypar, Gross. *Particle-Based Fluid Simulation for Interactive Applications.* SCA 2003 | poly6（密度）与 spiky 梯度 |
| 表面张力与附着 | Akinci, Akinci, Teschner. *Versatile Surface Tension and Adhesion for SPH Fluids.* ACM TOG 32(6), SIGGRAPH Asia 2013 | 内聚核与对称修正（LiquidForces），强度按 Kirkwood–Buff 由液体自身的表面张力标定（设计 §22）；曲率项和贴面液层内的内聚已去掉（§22） |
| 对势的表面能 | Kirkwood, Buff. *The Statistical Mechanical Theory of Surface Tension.* J. Chem. Phys. 17(3), 1949 | 设计 §22：γ = (π/8) n² ∫ r⁴ φ′(r) dr，内聚加速度 γ/(4ρh²J) Σ (m_j/ρ) C(r)，J = 7.457×10⁻⁴ |
| 人工黏性 | Monaghan. *Smoothed Particle Hydrodynamics.* Annu. Rev. Astron. Astrophys. 30, 1992 | 设计 §22：贴面液层中相互靠近的液柱之间 α c μ / H（LiquidLayer）；设计 §40：黏度和 XSPH 的对系数用一对的平均密度 (ρ_i + ρ_j)/2，力等大反向 |
| 黏性重力流 | Huppert. *The Propagation of Two-Dimensional and Axisymmetric Viscous Gravity Currents over a Rigid Horizontal Surface.* J. Fluid Mech. 121, 1982 | 设计 §40：液堆摊开的基准（半径 ∝ t^{1/8}） |
| 可变平滑长度 | Springel, Hernquist. *Cosmological Smoothed Particle Hydrodynamics Simulations: The Entropy Equation.* MNRAS 333, 2002 | 设计 §22 / §24：液层每柱的平滑长度 h_i = 1.6√(V/H)，按上一子步的 H 定（LiquidDensity） |
| SPH 浅水方程 | Rodriguez-Paz, Bonet. *A Corrected Smooth Particle Hydrodynamics Formulation of the Shallow-Water Equations.* Computers & Structures 83, 2005 | 设计 §18 / §22：贴面液层是深度平均的浅水 / 薄膜方程的粒子离散，高度 H 起“密度”的作用 |
| 自由表面判定 | Marrone, Colagrossi, Le Touzé, Graziani. *Fast Free-Surface Detection and Level-Set Function Definition in SPH Solvers.* J. Comput. Phys. 229, 2010 | 设计 §29：液层边缘的液柱，Σ A_k (x_k − x_i) ⊗ ∇W 的最小特征值 < 3/4，只有它们的接触线会开放 |
| 粒子合并 | Vacondio, Rogers, Stansby, Mignosa, Feldman. *Variable Resolution for SPH: A Dynamic Particle Coalescing and Splitting Scheme.* Comput. Methods Appl. Mech. Eng. 256, 2013 | 设计 §22 / §24：同层、贴在一处的液柱合并，质量与动量守恒（目标液柱收集来源），每 d² 至多一柱（ColumnMost）；拆分还没做 |
| 随机舍入 | Croci, Giles. *Effects of Round-to-Nearest and Stochastic Rounding in the Numerical Solution of the Heat Equation in Low Precision.* IMA J. Numer. Anal. 43(3), 2023；Connolly, Higham, Mary. *Stochastic Rounding and Its Probabilistic Backward Error Analysis.* SIAM J. Sci. Comput. 43(1), 2021 | 设计 §30：湿度图集（8 位、半精度）写回时随机取相邻的两个可存值，期望精确，小于半个台阶的蒸发、吸入、沉积不再被舍掉（AtlasStore） |
| 锐边钉住接触线 | Oliver, Huh, Mason. *Resistance to Spreading of Liquids by Sharp Edges.* J. Colloid Interface Sci. 59(3), 1977（Gibbs 不等式）；Tate. *On the Magnitude of a Drop of Liquid Formed under Different Circumstances.* Phil. Mag. 27, 1864 | 设计 §33：贴面液柱移过表面的边时留在边上，惯性 ρU² > γ(1 + cos θ_r)/H 或越边的重量 Mg > γ(1 + cos θ_r)w 才放开（LiquidFinish） |
| 向日葵排列 | Vogel. *A Better Way to Construct the Sunflower Head.* Math. Biosci. 44, 1979 | 设计 §22：射流每层截面上的粒子位置（LiquidEmit） |
| XSPH | Schechter, Bridson. *Ghost SPH for Animating Water.* ACM TOG 31(4), SIGGRAPH 2012（XSPH 的形式） | 速度平滑，引擎固定 0.01（Macklin & Müller 2013 的取值），不随液体（设计 §23） |
| 隐式黏度 | Weiler, Koschier, Brand, Bender. *A Physically Consistent Implicit Viscosity Solver for SPH Fluids.* CGF 37(2), Eurographics 2018 | 高黏液体的黏度拉普拉斯离散（LiquidViscosity）。论文用 CG 解到收敛；设计 §40 起每个子步按粒子对沿连线交换动量（等大反向，每对每遍封顶，只耗散），代替不收敛、不守恒动量的块 Jacobi |
| 剪切变稀（Cross 模型） | Cross. *Rheology of Non-Newtonian Fluids: A New Flow Equation for Pseudoplastic Systems.* J. Colloid Sci. 20, 1965 | 黏度随剪切率：μ = μ∞ + (μ0 − μ∞)/(1 + (Kγ̇)ⁿ)（规则包的 shearTime / shearExponent） |
| 接触角与水珠 | Wang, Mucha, Turk. *Water Drops on Surfaces.* ACM TOG 24(3), SIGGRAPH 2005 | 接触角滞后钉住水珠（贴面粒子的钉扎阈值）；P1：贴图空间的水珠 |
| 附着功 | Young–Dupré 关系（经典界面物理） | 附着 / 内聚比 (1 + cos θ)/2、脱离阈值 |
| 薄膜流 | Nusselt 薄膜（经典流体力学） | 贴面粒子沿表面滑动的黏性终速 ρ g h² / (3μ) |
| 湿材质外观 | Jensen, Legakis, Dorsey. *Rendering of Wet Materials.* EGWR 1999；Lekner, Dorf. *Why Some Things Are Darker When Wet.* Applied Optics 27(7), 1988 | 浸润表的 wetDarkening / wetIor（P1 着色用） |
| 牛奶的散射 / 吸收 | Jensen, Marschner, Levoy, Hanrahan 2001（见“皮肤”） | 规则包 liquids.yaml 的 milk（实测） |
| 液滴撞击的飞溅判据 | Mundo, Sommerfeld, Tropea. *Droplet-Wall Collisions: Experimental Studies of the Deformation and Breakup Process.* Int. J. Multiphase Flow 21(2), 1995 | 设计 §21 / §23：飞溅界限 K = We^⅝ Oh^−¼ = 57.7，We_c = 657 Oh^0.4（SplashWeber）；甩出的二次液滴比液滴小一个量级，润湿表面上液体留下 |
| 液滴的振荡与黏性阻尼 | Rayleigh. *On the Capillary Phenomena of Jets.* Proc. R. Soc. Lond. 29, 1879；Lamb. *Hydrodynamics*, 6th ed., 1932 | 设计 §23：不润湿表面上的回弹，液滴当阻尼毛细振子（ω² = 8γ/(ρR³)、阻尼率 5ν/R²），ε = exp(−πζ/√(1−ζ²))（Restitution） |
| 吸水 | Lucas 1918 / Washburn 1921（毛细吸水；按单位面积写成 V = S√t，S 为吸水速率） | P1 湿度图集：贴面液滴和液膜被多孔材质吸进去（LiquidDeposit、LiquidAtlasUpdate） |
| 薄膜方程（润滑近似） | Oron, Davis, Bankoff. *Long-Scale Evolution of Thin Liquid Films.* Rev. Mod. Phys. 69(3), 1997 | P1b：图集上的膜流 q = h³/(3μ)(ρ g_t − ∇p)，p = −γ∇²h − Π（LiquidFilm*） |
| 拆分压与去润湿 | Schwartz, Eley. *Simulation of Droplet Motion on Low-Energy and Heterogeneous Surfaces.* J. Colloid Interface Sci. 202, 1998 | P1b：Π(h) = B[(h*/h)³ − (h*/h)²]，部分润湿表面上的膜缩成接触角 θe 的水珠 |
| 网格上的薄膜 | Azencot, Vantzos, Wardetzky, Rumpf, Ben-Chen. *Functional Thin Films on Surfaces.* SCA 2015 | P1b：同一套方程在曲面上做水珠（这里改成在 UV 图集上、显式子步） |
| 水珠滑落的阈值 | Furmidge. *Studies at Phase Interfaces I: The Sliding of Liquid Drops on Solid Surfaces.* J. Colloid Sci. 17, 1962 | P1b：接触角滞后 γ(cos θr − cos θa) 钉住膜和水珠，水珠尺寸取球冠关系 L = 2h/tan(θe/2) |
| 薄膜方程、接触线的楔形耗散 | de Gennes. *Wetting: Statics and Dynamics.* Rev. Mod. Phys. 57(3), 1985；Cox. *The Dynamics of the Spreading of Liquids on a Solid Surface.* J. Fluid Mech. 168, 1986 | 设计 §18：贴面液层的接触线每单位长度、单位速度的黏性阻力 3μ ln(L/λ)/θ |
| SPH 拉普拉斯 | Brookshaw. *A Method of Calculating Radiative Heat Diffusion in Particle Simulations.* Proc. ASA 6(2), 1985 | 设计 §18 / §22：液层毛细压力 −γ∇²H 里的 ∇²H（LiquidLayerCurvature） |
| Wendland 核 | Wendland. *Piecewise Polynomial, Positive Definite and Compactly Supported Radial Functions of Minimal Degree.* Adv. Comput. Math. 4, 1995；Dehnen, Aly. *Improving Convergence in SPH Simulations without Pairing Instability.* MNRAS 425, 2012 | 设计 §18：液层高度的二维核（C2，不出配对不稳定） |
| 切平面基 | Duff, Burgess, Christensen, Hery, Kensler, Liani, Villemin. *Building an Orthonormal Basis, Revisited.* JCGT 6(1), 2017 | 液层接触线的 16 个方向（TangentBasis） |
| 水洼高度 | de Gennes, Brochard-Wyart, Quéré. *Capillarity and Wetting Phenomena.* Springer, 2004 | P1b：膜最厚到重力压平的大水珠的高度 2ℓc·sin(θe/2)，再多就聚成滴、变回粒子（LiquidFilmDropSum / LiquidFilmDrops） |
| 拖出的液膜 | Landau–Levich–Derjaguin 膜厚 h = 1.34 ℓc Ca^(2/3)（经典界面流体力学） | P1：滑动液滴身后留下的膜（乘 cos² 后退角：不润湿的表面几乎不留） |
| 计划：多分辨率的取舍 | Solenthaler, Gross. *Two-Scale Particle Simulation.* ACM TOG 30(4), 2011；Winchenbach, Hochstetter, Kolb. *Infinite Continuous Adaptivity for Incompressible SPH.* ACM TOG 36(4), 2017 | 设计 §16：为什么细粒子层是单独的一套求解而不是同解混大小粒子 |
| 计划：两层之间的耦合 | Akinci, Ihmsen, Akinci, Solenthaler, Teschner. *Versatile Rigid-Fluid Coupling for Incompressible SPH.* ACM TOG 31(4), 2012 | 设计 §16：另一层的粒子当边界采样计入密度 |
| 计划：表面张力的步长限制 | Brackbill, Kothe, Zemach. *A Continuum Method for Modeling Surface Tension.* J. Comput. Phys. 100, 1992 | 设计 §16：细层子步 dt < √(ρ d³ / (2πγ)) 的检查 |
| 屈服应力 | Papanastasiou. *Flows of Materials with Yield.* J. Rheology 31(5), 1987；Balmforth, Craster. *A Consistent Thin-Layer Theory for Bingham Plastics.* J. Non-Newtonian Fluid Mech. 84, 1999 | 设计 §17：3D 粒子的正则化有效黏度（YieldViscosity）；有屈服应力的膜的流量 q = ρ g_t (h − h₀)² (2h + h₀) / (6μ)（FilmFaceFlux）；贴面液层的壁面静摩擦 τ_y/(ρH) |
| 计划：黏弹拉丝 | Barreiro, García-Fernández, Alduán, Otaduy. *Conformation Constraints for Efficient Viscoelastic Fluid Simulation.* ACM TOG 36(6), 2017；对照 Clavet, Beaudoin, Poulin. *Particle-based Viscoelastic Fluid Simulation.* SCA 2005 | 设计 §17：每粒子构象张量作为 PBF 约束 |
| 屏幕空间液面 | van der Laan, Green, Sainz. *Screen Space Fluid Rendering with Curvature Flow.* I3D 2009；Truong, Yuksel. *A Narrow-Range Filter for Screen-Space Fluid Rendering.* I3D 2018 | P2 液面（设计 §15）：前表面溅射、平滑深度（LiquidSurfaceSplat / Filter）；这里的滤波按液体的表面张力尺度取半径 |
| 浑浊液层的光学 | Kubelka, Munk. *Ein Beitrag zur Optik der Farbanstriche.* Z. Tech. Phys. 12, 1931 | P2 液面（设计 §15，LiquidSurface.shader）：厚 L 的浑浊层的漫反射 R、透射 T（双曲函数解） |
| KM 系数与输运系数 | van Gemert, Star. *Relations between the Kubelka-Munk and the Transport Equation Models for Anisotropic Scattering.* Lasers Life Sci. 1(4), 1987 | 液面的 KM 层：漫射光下 K = 2σa、S = (3/4)σs′ − (1/4)σa（LiquidSurface.shader） |
| 盖在反射底面上的浑浊层 | Haase, Meyer. *Modeling Pigmented Materials for Realistic Image Synthesis.* ACM TOG 11(4), 1992 | P2 液面：贴在皮肤、衣服上的液层 R_总 = R + T²·R_g / (1 − R·R_g) |
| 计划：各向异性椭球 | Yu, Turk. *Reconstructing Surfaces of Particle-Based Fluids Using Anisotropic Kernels.* ACM TOG 32(1), 2013 | P2 程序化 BLAS 直接追液体 |
| 计划：海面 | Tessendorf. *Simulating Ocean Water.* SIGGRAPH 2001 course notes | P3 海与池（FFT 频谱高度场） |
| 计划：XPBD（通用约束） | Macklin, Müller, Chentanez. *XPBD: Position-Based Simulation of Compliant Constrained Dynamics.* MIG 2016 | 以后布料、头发、肉体挤压的约束（带柔度，与迭代次数无关） |
| 计划：高黏备选 | Hu, Fang, Ge, Qu, Zhu, Pradhana, Jiang. *A Moving Least Squares Material Point Method with Displacement Discontinuity and Two-Way Rigid Body Coupling.* ACM TOG 37(4), SIGGRAPH 2018 | MLS-MPM，和 PBF + 隐式黏度对照 |
