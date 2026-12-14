# 视觉 Pipeline 工具链与离线回归架构（C# + HALCON 基线）

> 沉淀自对「方法组合 vs 视觉工具链」及「非阻塞交互 ROI / 离线批量回归」的架构讨论，供下一个机器视觉上位机项目（.NET 8 + WPF + HALCON）直接落地。
> 解决的问题：**打破“写死在单一测量函数里的手工作坊模式”，用轻量级的「工具链（Pipeline）+ 检测上下文（Context）」支撑多检测项扩展、现场局部屏蔽（Bypass）、单步调试、非阻塞 ROI 示教以及离线批量回归验证。**
> 相关文档：`知识库-上位机框架设计.md`（显示与计算解耦）、`知识库-双层设备状态机架构.md`（顶层 E10 与引擎关系）、`知识库-数据库需求清单.md`（`Measurement` / `MeasurementItem` 落库）、`知识库-项目优化清单.md`（V1~V3）。

## 0. 决策摘要

| 场景特征 | 推荐方案 | 理由 |
|---|---|---|
| 确定只有 1~2 个固定检测项，所有产品流程完全一致，只调阈值和模板 | **保留过程式方法组合**（补齐“算法不画图 + 完整 `Dispose`”） | 简单直观，半夜排障一眼看到底，不搞过度设计 |
| 检测项 ≥ 3 个 / 不同产品需增减或开关检测项 / 现场要单步调试或临时屏蔽 / 需多工位复用与批量回归验收 | **轻量级 `VisionPipeline` + `InspectionContext`** | 200~300 行骨架即可拿到 80% 商业视觉平台的扩展与调试能力 |
| 通用视觉平台（需客户在现场任意拖拽连线编排流程图） | 商业平台或独立研发团队 | **单个设备项目严禁从零手写拖拽式流程图编辑器**，投入产出比极低 |

**一句话总纲**：

> **把“写死的步骤调用 + 手递手传 `out` 参数”升级为“随行托盘（`InspectionContext`）+ 统一规格的独立工具列表（`IVisionTool`）”；算法只往托盘放结果和轮廓、绝不碰界面，顺手就能获得单步调试、局部屏蔽和离线批量跑分三大红利。**

## 1. 痛点对照：过程式方法组合 vs 对象化工具链

把检测流程类比成工厂装配线：**每个视觉工具 = 流水线上的专职工人，检测上下文 = 在工位间移动的随行托盘。** 工人之间互相不认识，只认托盘。

| 对比维度 | 过程式方法组合（旧 Demo） | Pipeline + Context（新基线） |
|---|---|---|
| **流程编排** | 顺序硬编码在 `Measure()` 里；加减检测项或临时屏蔽某一项必须改代码加 `if` | 流程是一个**工具列表**（随配方配置），勾掉开关即跳过（Bypass），主流程零改动 |
| **数据传递** | 方法签名各异，动辄 7~10 个 `out` 参数；外层靠胶水代码手递手把 `homMat2d_T` 传给下一步 | **统一签名 `Run(InspectionContext)`**；定位把仿射矩阵放进托盘，下游工具按需自取 |
| **工具独立性** | Helper 是无状态函数库，参数、开关、耗时、显示全散落在窗体里 | 每个 `IVisionTool` 自包含：自带名称、启用开关、专属参数、耗时统计与轮廓输出 |
| **下游接入（UI/存库/报表）** | 每加一个检测项，显示画图、写库、耗时统计全要跟着改 | 下游只认托盘里的结果列表与图层集合；**加 10 个检测项，UI 渲染和存库代码零改动** |

## 2. 核心架构：三个小零件（拒绝过度设计）

```text
[原图 + WorkpieceId] ──装入──▶ InspectionContext（随行托盘）
                                      │
          ┌───────────────────────────┼───────────────────────────┐
          ▼                           ▼                           ▼
   Tool 1: 模板定位             Tool 2: 卡尺找圆            Tool 3: 表面划痕
   (读原图 → 写 HomMat2D       (读原图 + HomMat2D          (IsEnabled=false
    + 定位轮廓 + 耗时)          → 写直径/OK + 圆轮廓)        → 自动跳过 Bypass)
          │                           │                           │
          └───────────────────────────┴───────────────────────────┘
                                      ▼
                     托盘到达终点（总判定 + 明细列表 + 所有待画图层 + 分步 CT）
                       ├─▶ UI 渲染器（原子刷新一次上屏，不闪）
                       ├─▶ IO / PLC（总 OK/NG 立即输出）
                       └─▶ Storage / 存图队列（异步落库 + 按需存图）
```

### 2.1 零件一：随行托盘（`InspectionContext`）

职责：承载**单帧检测的全部输入、中间基准、各步结果、待显示图形和耗时**，并实现 `IDisposable` 统一托管这一帧产生的全部 HALCON 非托管对象。

```csharp
/// <summary>单帧检测上下文（随行托盘）。一帧一个实例，用完由调用方统一 Dispose。</summary>
public sealed class InspectionContext : IDisposable
{
    public string WorkpieceId { get; }
    public HImage SourceImage { get; }                  // 输入原图（只读，不销毁外部所有权或明确转移）
    public HHomMat2D? FixtureHomMat2D { get; set; }     // 定位工具写入的基准仿射矩阵

    public List<ToolResult> ToolResults { get; } = new();      // 各工具数值、判定、错误码、耗时
    public List<GraphicOverlay> Overlays { get; } = new();     // 各工具产出的待渲染 XLD/Region/文字
    public bool IsOverallOk => ToolResults.All(r => r.IsOk || r.IsBypassed);

    public void Dispose()
    {
        foreach (var item in Overlays) item.Dispose();
        Overlays.Clear();
        FixtureHomMat2D?.Dispose();
    }
}
```

### 2.2 零件二：标准工具契约（`IVisionTool`）

职责：把每一种视觉能力（模板匹配、找圆、找直线、Blob 缺陷、OCR、二维码、深度学习推理）封装成规格统一的独立单元。

```csharp
public interface IVisionTool : IDisposable
{
    string Name { get; }                // 工具显示名，如 "内径卡尺圆1"
    bool IsEnabled { get; set; }        // 现场一键屏蔽（Bypass）开关
    bool AbortOnFail { get; }           // 失败时是否中断后续工具（如定位失败必中断，缺陷失败可继续测尺寸）

    ToolResult Execute(InspectionContext context);
}
```

### 2.3 零件三：流水线执行器（`VisionPipeline`）

职责：按顺序遍历工具列表、统一做 `Stopwatch` 耗时埋点、统一兜底异常、支持**单步调试跑到第 N 步**。

```csharp
public sealed class VisionPipeline
{
    private readonly IReadOnlyList<IVisionTool> _tools;

    public void Run(InspectionContext context, int? stopAtStep = null)
    {
        int limit = stopAtStep ?? _tools.Count;
        for (int i = 0; i < Math.Min(limit, _tools.Count); i++)
        {
            var tool = _tools[i];
            if (!tool.IsEnabled)
            {
                context.ToolResults.Add(ToolResult.Bypassed(tool.Name));
                continue;
            }

            var sw = Stopwatch.StartNew();
            ToolResult result;
            try
            {
                result = tool.Execute(context);
            }
            catch (Exception ex)
            {
                result = ToolResult.Error(tool.Name, "TOOL_EXCEPTION", ex);
            }
            sw.Stop();
            result.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            context.ToolResults.Add(result);

            if (!result.IsOk && tool.AbortOnFail) break;
        }
    }
}
```

## 3. 坐标系跟随与多工具解耦

视觉测量中最容易把工具写死耦合的就是**定位跟随**：

* **旧写法**：外层把 `FindShapeMode` 的 `out homMat2d_T` 接出来，逐个塞进后面的测量函数。如果多了 2 个定位基准（比如先粗定位再精定位，或者左右两个独立基准），参数传递瞬间失控。
* **新基线**：定位工具执行完，把基准矩阵挂到 `context.FixtureHomMat2D`（多基准时可用字典 `context.Fixtures["Main"]`）；下游所有测量/缺陷工具在 `Execute()` 开头自行读取基准矩阵，对自己的示教 ROI 做仿射变换。
* **效果**：定位工具换成“形状匹配”、“相关性匹配”还是“找边交点定位”，下游的测圆、测距、缺陷工具**一行代码都不用改**。

## 4. 非阻塞交互 ROI（告别阻塞式画框）

| 维度 | 旧式阻塞绘制（`DrawRectangle2` / `draw_spoke3`） | 非阻塞交互对象（`HDrawingObject` + `HSmartWindowControl`） |
|---|---|---|
| **交互体验** | 画框期间整个 UI 线程被算子卡死，不能缩放、不能拖动、不能点其他控件 | 像在 PPT 里拖放图形，**可随时滚轮放大看像素边缘、拖拽微调、实时预览拟合结果** |
| **异常风险** | 操作员没点右键就切窗口或关窗，极易引发假死或句柄崩溃 | 生命周期受控，取消编辑直接销毁交互对象，无阻塞风险 |
| **工程结构** | 交互绘制被迫写进算法类内部（破坏“算法不碰 UI”原则） | 交互对象完全归属 UI 示教层；点“确认”后只把纯几何坐标（Row/Col/Radius/Phi）回写进工具参数 |

**落地约定**：交互示教只存在于顶层状态机处于 `ENG`（工程模式）时；交互层只负责产出**纯数值几何参数**，绝不把窗口句柄传进 `IVisionTool`。

## 5. 离线批量回放与回归测试（交付验收核武器）

现场调参最怕的事故：**为了修 1 张漏检图把阈值调低，上线半小时后把 50 张好产品误杀成 NG。**

因为 `VisionPipeline` 和 `InspectionContext` **完全不依赖相机和 UI 窗口**，可以零成本复用同一条流水线做出“离线批量回归工具”：

### 5.1 标准用法

1. **建立回归图库**：按目录存放已人工复核的样本集（例如 `Samples/OK/` 放 200 张良品图，`Samples/NG/` 放 50 张缺陷图）。
2. **一键无头跑分**：遍历目录，逐张构造 `InspectionContext` 喂给当前配方对应的 `VisionPipeline`（全速跑，不加 `Sleep`，不刷界面）。
3. **自动产出体检报告**：

| 回归指标 | 计算口径 | 现场验收意义 |
|---|---|---|
| **过杀率（False Reject）** | 已知 OK 图中被判 NG 的比例 | 决定产线会不会频繁误报警停线 |
| **漏检率（False Accept）** | 已知 NG 图中被判 OK 的比例 | 决定有没有不良品流出给客户（质量红线） |
| **平均 CT / P95 CT / 最大 CT** | 统计全量样本的流水线总耗时与各工具分步耗时 | 提前暴露偶发耗时尖刺，验证是否满足产线节拍 |
| **错判清单** | 自动列出每一张过杀/漏检的图片路径与失败工具名 | 点击清单即可单张加载到界面复盘，精准调参 |

## 6. 与现有知识库框架的衔接

| 对接模块 | 衔接方式 |
|---|---|
| **`RunEngine` / 多工位并行** | 每个工位持有一条独立的 `VisionPipeline` 实例；每来一帧创建新 `InspectionContext`，算完移交下游 |
| **统一渲染器（V1/V3）** | 渲染器只接收 `InspectionContext.Overlays`，用 `flush_graphic=false/true` 一次性把原图和所有工具轮廓上屏，画完 `Dispose` 上下文 |
| **数据库（`MeasurementItem`）** | `context.ToolResults` 天然一一对应明细表的每一行（工具名、实测值、上下限、判定、耗时） |
| **双层状态机（E10）** | 连续 NG 次数超阈值（风控）或工具抛出硬件/算法级阻塞异常时，由引擎上报给 `DeviceStateCoordinator` 决定切 `UDT` |

## 7. 防坑清单（C# + HALCON 视觉专属）

1. **多工位并行绝不共享 `IVisionTool` / HALCON 模型句柄**：HALCON 模板句柄不是线程安全的；4 个工位并行时，必须各自实例化自己的 `VisionPipeline` 并各自加载模板。
2. **明确 `InspectionContext` 的释放所有权**：一帧检测结束后，如果 UI 渲染是异步封送的，必须在**渲染完成（或被下一帧顶掉）之后**再调用 `context.Dispose()`，绝不能一边在 UI 画轮廓一边在算法线程把它释放掉。
3. **参数快照防脏读**：一帧开始进入 `Pipeline.Run()` 前，工具应读取不可变参数快照（或在顶层状态机 `PRD` 状态下彻底锁定 UI 参数编辑），杜绝“工具 1 用旧参数、工具 2 用新参数”。
4. **用面向对象封装类替代裸 `HObject`/`HTuple`**：优先使用 `HImage`、`HRegion`、`HXLDCont`、`HHomMat2D`、`HShapeModel`，自带 `IDisposable` 且在编译期防止把 `Region` 当 `Image` 传错。
5. **把“连续 NG 熔断”做成 Pipeline 外的统一风控规则**：不要写死在单个工具里；由运行引擎统计连续 NG 计数，达到阈值（如连续 5 件）立即上报顶层状态机切 `UDT`（`UDT/Vision/ConsecutiveNgLimit`），防止光源熄灭或镜头松动导致整批报废。
6. **克制抽象，不造轮子**：工具顺序用配置列表（JSON/INI）描述即可，**不要自己写画布拖拽连线 UI**；除非项目明确要求做通用视觉平台。

## 8. 迁移路径与落地检查清单

### 8.1 从现有 Demo 迁移的 4 步

1. **先建托盘**：定义 `InspectionContext` 与 `ToolResult`，把算法里所有 `DispObj`/`disp_message` 改成往 `context.Overlays` 里塞对象。
2. **拆出工具**：把现有的“模板匹配”和“卡尺找圆”分别包成 `ShapeMatchTool` 和 `CircleMeasureTool`，统一实现 `IVisionTool`。
3. **接上流水线**：用 `VisionPipeline` 替代原来写死的 `Measure()`，顺手加上每步 `Stopwatch` 耗时和 `IsEnabled` 开关。
4. **补齐交互与回放**：示教层换用 `HSmartWindowControl` + `HDrawingObject`；再花半天写一个调用 `VisionPipeline.Run()` 的离线文件夹批量回放窗口。

### 8.2 落地检查清单

- [ ] 每个视觉工具实现统一接口 `IVisionTool`，自带 `IsEnabled` 开关与 `AbortOnFail` 策略
- [ ] 工具内部零 UI 引用（不出现窗口句柄、`DispObj`、`disp_message`）
- [ ] 定位矩阵通过 `InspectionContext` 向下游传递，消灭多参数 `out` 接力
- [ ] `VisionPipeline` 自动统计每个工具的耗时（ms）与总 CT
- [ ] 支持单步运行到第 N 步（`stopAtStep`）便于现场排障
- [ ] `InspectionContext` 实现 `IDisposable`，所有中间 `HObject`/轮廓有明确的创建与释放归属
- [ ] 示教 ROI 采用非阻塞 `HDrawingObject`，支持边缩放边微调
- [ ] 内置离线批量回放模式，调参后可一键输出 OK/NG 图库的过杀率、漏检率与 P95 CT

## 一句话收尾

> **过程式方法组合解决的是“代码别全堆在一个函数里”，而轻量级 `VisionPipeline` + `InspectionContext` 解决的是“多检测项可插拔、现场可一键屏蔽与单步调试、离线可批量回归验收”。用三个小零件搭起 200 行骨架，就能让你的 C# + HALCON 项目从单机脚本跨入可复制的工业视觉平台架构。**
