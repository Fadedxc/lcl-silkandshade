# LcL-SilkAndShade（丝与影）结构拆解

- 源码仓库：https://github.com/csdjk/LcL-SilkAndShade （MIT，原创代码和文档）
- 在线试玩：https://csdjk.github.io/LcLGenshinImpact/viewer/ （另一个仓库，只放 Unity WebGL 编译成品）
- 分析基线：commit `4b95b07`（2026-12-12）
- 引擎：Unity 2021.3.0f1 + URP 12.1.6，C# 约 17,100 行，Shader/HLSL 约 4,200 行

## 一句话结论

这不是「一个丝袜网格 + Unity Cloth」。丝袜本体是**画在身体网格上的 Shader**（用绑定姿态坐标做腿部展开图），只有被捏起拉扯的那一小片才临时生成一张可动的网格；破洞是**一张画在材料坐标里的损伤贴图**，所以下拉袜口时破洞和花纹会跟着布料一起走。仓库只有代码：**没有场景、没有预制体、没有模型、没有贴图、没有材质资产**（Assets 全部约 1.5 MB 纯代码），克隆下来跑不出在线版，只能在空场景开织物预览窗口，或把算法接到自己的角色上。

## 目录结构

```
Assets/
  Scripts/Stockings/   核心：织物交互（约 30 个文件）
  Scripts/Render/      URP Renderer Feature、角色光照、平面反射、毛玻璃
  Scripts/Tools/       相机控制、UI 事件
  Scripts/Wallpaper/   壁纸模式会话与指针输入
  Shaders/             ToonBody / ToonFace + Libs/Stocking.hlsl 等
  Resources/Stockings/ 运行时加载的 Shader（纱线、衬里、手套、玻璃）
  Editor/              烘焙工具、Shader GUI、冒烟/回归测试
  Plugins/             WebGL 加载桥（.jslib）
Docs/                  Integration.md 接入指南 + 演示图/录屏（约 8.9 MB）
Tools/                 可选离线脚本（音频、移动端资产、Pages 运行时）
Packages/ ProjectSettings/
```

## 核心机制（四层）

### 1. 表面层 StockingSurface.cs（791 行）
- 运行时读烘焙好的 `Surface.bytes`（SRF3 格式）：每个三角形的抓取区域（GrabRegion：腿/裙摆/飘带/袖子/耳坠等 16 种）、绑定坐标、骨骼权重。
- 拾取不用物理射线打 SkinnedMesh：自建 BVH 式拾取树（叶子 16 个三角形，节点记录能移动它的骨骼），射线到叶子才做蒙皮求交。
- 身体网格第 3 套 UV（通道 2）存绑定坐标，`w` 分量编码左右腿/区域——Shader 靠它知道「这是哪条腿、多高」。

### 2. 材质层 Stocking.hlsl + ToonBody.shader（1398 行）
- 腿部展开图：`HoseChart()` 用 atan2 绕腿轴算 U、高度算 V，腿中心线是硬编码公式（`0.031 + 0.047*y` 等，按刻晴网格标定）。
- 17 款预设（HosieryCollection.cs）：7 种针织图案（星星/素面/渐变/蕾丝/菱格/网纹/过膝）+ 过膝款 6 种设计，参数含染色、光泽、粗糙度、弹性、破口大小。
- 袜口下拉的堆叠褶皱是纯公式：`MaterialHeight` / `WornHeight` 在「材料坐标 ↔ 穿着坐标」之间互逆转换，C# 和 HLSL 各一份、必须同步。布料长度被压缩进袜口下方一条窄带里，形成堆叠感，不需要真实布料模拟。

### 3. 损伤层 StockingDamage.cs（543 行）+ TearProfile.cs（174 行）
- 一张 1024×2048 损伤图集：上下两张腿展开图，R=缺失纱线、G=压缩边缘、 B=残存纱线、A=皮肤起伏。
- 破口轮廓由 TearProfile 按力度、拉力方向、随机种子生成（最小开口半宽 14 mm、半长 28 mm），**同一条轮廓同时喂给损伤贴图和断纱网格**，所以洞口和卷边永远对齐。
- 破口记在材料坐标里 → 下拉袜口时洞跟着布走；支持撤销/重演历史（存种子重放）。

### 4. 动态层 StockingPatch.cs（1165 行）+ TornYarn.cs（955 行）
- 捏起拉扯时，临时从身体表面切出一小片网格（Lifted knit），节点弹簧模拟 120 Hz 定步长，带接触、回弹、皱褶、撕裂载荷；松手后弹簧拉回腿面。
- TornYarn 生成洞口边缘的卷边和断纱条带，绑定到皮肤同一三角形，动画走 GPU 蒙皮；每个破口独立上传，互不影响。
- StockingHemDrag.cs（318 行）管袜口拖拽：按下到松手全程锁定所有权，滑过另一条腿/破洞/皮肤不会误触发撕裂；含滑动、卷边、松手回弹的弹性模型。
- 飘带 RibbonSimulation（7 关节骨骼链 + 胶囊碰撞）和裙摆 SkirtSimulation（28×7 约束网格，XPBD 式 compliance）是独立的两套小模拟，只写骨骼、不改网格拓扑。

## 编辑器与测试

- 烘焙：StockingBake / GarmentBake / WardrobeBake / YaeMikoBake / StarRailWardrobeBake——把交互数据、区域划分、预设写进网格和资产；原入口依赖未提供的 `Assets/AssetsRaw/KeQin/...`，缺失时菜单禁用。
- 回归测试以冒烟测试形式存在（StockingContactSmoke、YaeMikoViewerSmoke 等），最新提交就是「修复丝袜拉扯穿透腿面，加入八重神子与刻晴全款式接触回归测试」——作者在认真做接触防穿透。
- SilkFabricPreview 是唯一开箱能用的东西：Tools → Silk and Shade → Fabric Preview，空场景调力度/角度/种子看破口形状。

## 对我们的价值 / 移植难度

可借鉴的是算法，不是代码本身（Unity C# → Three.js 要重写）：

1. **材料坐标损伤图集**——破洞/湿痕记在布料坐标里，下拉袜口时跟着走。filament 实验室的雨痕是 UV 锚定的，思路同源；这套多了「材料↔穿着」互逆公式，堆叠褶皱不用模拟。
2. **TearProfile 种子轮廓**——力度+方向+种子生成不规则破口，轮廓与断纱共用。filament 的撕扯缺残纱和亮边（2026-12-01 你指出过），这正是 TornYarn 补的那块。
3. **捏起小片网格 + 弹簧节点**——只对被拉的那一小片做模拟，其余全是 Shader，便宜且稳；Pei 页面 9.8 MB 上限下也放得下（纯代码）。
4. 硬编码标定很多：腿中心线、袜口高度 0.666、腰高 0.955、裙摆半径等全是按刻晴/八重神子网格的米制坐标。接到 Pei（约 1.84 m、DAZ 骨架）要全部重新标定，接入指南 Docs/Integration.md 明确说了「只改文件名无法完成适配」。

许可：原创代码 MIT，可用可改，保留版权声明即可；角色模型/贴图/音频不在仓库内，也没有再分发许可。
