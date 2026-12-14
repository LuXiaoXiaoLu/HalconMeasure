# 相机 SDK 采图与图像内存交接架构（C# + 海康 MVS V2 + HALCON）

> 沉淀自「Measure.Halcon.Demo」从 HALCON `OpenFramegrabber` 迁移至海康 MVS .NET V2 SDK（回调 + 队列解耦）过程中的内存与性能分析，供当前项目与后续新上位机项目复用及面试复盘。
> 解决的问题：**图像从相机 SDK 缓存进入视觉算法库（HALCON / OpenCV）时，内存怎么流转、会不会触发 C# GC 卡顿、回调里该做哪些事、以及何时该拷贝/克隆/零拷贝。**
> 相关文档：[知识库-上位机框架设计.md](./知识库-上位机框架设计.md)（线程模型与显示计算解耦）、[知识库-设备信号通道分配.md](./知识库-设备信号通道分配.md)（硬触发与通道分工）、[知识库-视觉 Pipeline 工具链与离线回归架构.md](./知识库-视觉%20Pipeline%20工具链与离线回归架构.md)（`InspectionContext` 句柄托管）。

---

## 0. 决策摘要

| 模式 | 队列类型 | 回调内动作 | 消费线程动作 | 典型适用场景 | 推荐度 |
|---|---|---|---|---|---|
| **模式 1：回调内深拷贝转算法图** | `BlockingCollection<HObject>` | `PixelDataPtr` → `GenImage1` → 入队 → 立刻 `e.FrameOut.Dispose()` | 直接拿 `HObject` 跑算法 → `Dispose()` | **常规黑白 `Mono8` / 直出 `RGB8` 面阵**（单帧几 MB，≤ 30fps） | **首选（80% 项目）** |
| **模式 2：回调内 `Clone()`，外部重转换** | `BlockingCollection<IFrameOut>` | `Clone()` 原始字节入队 → 立刻 `e.FrameOut.Dispose()` | `ConvertPixelType`（转色/解码）→ `GenImage` → 释放 `converted` 与 `cloned` | **高像素彩色 `Bayer` 需 CPU 去马赛克**、或无损压缩需解码的中高帧率场景 | 按需采用 |
| **模式 3：零拷贝借指针（延迟归还）** | `BlockingCollection<IFrameOut>` | 原始 `e.FrameOut` 直接入队（**不释放**） | `GenImage1Extern` 借指针计算 → **先** `hImage.Dispose()` → **再** `frameOut.Dispose()` | **超高像素（数千万）/ 超高速线扫**，纯拷贝带宽已成瓶颈（主要限 `Mono8`） | 仅极限性能场景 |
| **❌ 反模式（禁止）** | `BlockingCollection<byte[]>` | 读 `IImage.PixelData` 转 C# 托管数组 | 再拷给 HALCON / OpenCV | **任何连续工业产线均不推荐** | **严禁** |

**一句话总纲**：

> **用非托管指针（`PixelDataPtr`）直接在 C++ 内存之间交接，彻底绕开 C# 托管大对象堆（LOH）和 Full GC 停顿；普通黑白测量直接采用「模式 1（回调内 ~0.5ms 深拷贝 + 秒还 SDK 缓存）」，是最稳妥、简洁的工程平衡点。**

---

## 1. 先区分两层「图像传输」

工业视觉里常说的“图像传输”实际分为两个层面，讨论方案时不要混淆：

1. **硬件总线传输（相机 → 电脑主板内存）**
   - 指 GigE Vision（网口 GVSP）、USB3 Vision、CameraLink、CoaXPress 等物理与协议链路；数据到达主机后写入**相机 SDK 驱动层管理的非托管内存池**。
2. **进程内内存交接（SDK 缓存 → 视觉算法库内存）**
   - 本文核心讨论的层面：数据已经到了电脑内存里，如何把像素从海康 SDK 的缓冲区交给 HALCON（或 OpenCV / VisionPro）去计算，同时做到**不丢帧、不卡 GC、不泄漏内存**。
   - 不管换什么品牌相机 SDK（海康 / Basler / 大恒）或什么算法库（HALCON / OpenCV / VisionPro），进程内交接都遵循本文的三种标准模式。

---

## 2. 底层基石：三块内存模型（非托管 vs 托管 GC）

在 C# + 海康 SDK（C++）+ HALCON（C++）的混合进程中，同时存在**三块互不相通的内存区域**：

```text
┌──────────────────────────────┐    GenImage1 (非托管→非托管)    ┌───────────────────────────────┐
│ ① 海康 SDK 非托管缓存池       │ ───────── memcpy 5MB ────────▶ │ ② HALCON C++ 内部非托管内存池  │
│ (C++ 底层固定 N 个槽位循环用)  │                                │ (不进 .NET GC，不占 LOH!)       │
│  e.FrameOut.Image            │                                │ 存放实际的 5MB 像素数据         │
│  ↑                           │                                │ ↑                             │
│  finally 立刻归还槽位         │                                │ RunEngine 测完 finally Dispose │
│  e.FrameOut.Dispose()        │                                │ 立刻释放回 HALCON 内存池        │
└──────────────────────────────┘                                └───────────────────────────────┘
                                                                                ▲ (仅一个几十字节的句柄)
                                                                  ┌─────────────┴───────────────┐
                                                                  │ ③ .NET 托管堆 (GC 管理)      │
                                                                  │ C# 的 HObject 包装壳对象     │
                                                                  │ （类似几十字节的“提货单”）   │
                                                                  └─────────────────────────────┘
```

### 2.1 为什么必须用 `PixelDataPtr`，而绝不能用 `PixelData`？

| 属性 | 返回类型 | 内存路径 | 对系统稳定性的影响 |
|---|---|---|---|
| `IImage.PixelData` | `byte[]`（托管数组） | 海康非托管 → **C# 托管堆 LOH** → HALCON 非托管 | **极差**：.NET 中 ≥ 85KB 的对象直接进入**大对象堆（LOH）**；5MB 图像反复分配会频繁触发 **Full GC（Gen2）**，导致所有 C# 线程**全停（STW）几十~上百毫秒**，表现为周期性莫名卡顿与丢帧 |
| `IImage.PixelDataPtr` | `IntPtr`（8 字节内存地址） | 海康非托管 ──直接 `memcpy`──▶ HALCON 非托管 | **极佳**：几 MB 像素全程未在 C# 托管堆分配 1 字节；进入 C# 托管堆的只有几十字节的 `HObject` 外壳，Gen0 GC 微秒级回收，**零 LOH 压力、无 GC 抖动** |

### 2.2 为什么漏调 `HObject.Dispose()` 必然爆内存？

- C# 里的 `HObject` 变量只是一个几十字节的「提货单（句柄）」，真正占 5MB~20MB 的像素在 **② HALCON 非托管内存**里。
- 如果扔掉 `HObject` 却不调用 `.Dispose()`，.NET GC 只能看到托管堆上多了几十 KB 废纸，认为内存充裕不触发回收；而背后的 HALCON 非托管内存会持续暴涨直至抛出 **`#2106 Out of memory`** 崩溃。
- **铁律**：凡是代表非托管图像的对象（`IFrameOut`、`Clone()` 副本、`ConvertPixelType()` 产出的 `IImage`、`HObject`），**所有正常路径、异常路径、队列满丢帧路径、停机清队路径都必须 100% 配对 `Dispose()`**。

---

## 3. 耗时与内存账（按硬件带宽量化，不凭感觉）

现代工控机 DDR4/DDR5 内存拷贝带宽通常为 **15~40 GB/s**（保守按 **10 GB/s ≈ 10 MB/ms** 估算）。以常见 **500 万像素（2448 × 2048）** 工业相机为例：

### 3.1 单帧转换耗时估算

| 像素格式与转换操作 | 数据量 | 典型耗时 | 性能判断 |
|---|---|---|---|
| `Mono8` 黑白 → `GenImage1` | ~5 MB | **约 0.3 ~ 0.8 ms** | 纯 `memcpy`，相比 50~200ms 算法耗时不到 1%，**可放心留在回调中** |
| `RGB8_Packed` 彩色 → `GenImageInterleaved` | ~15 MB | **约 2 ~ 5 ms** | 需将 `RGBRGB` 交错字节拆分为 HALCON 的 R/G/B 三个平面，常规帧率可接受 |
| `BayerRG8` → `ConvertPixelType` → `GenImageInterleaved` | 5 MB → 15 MB | **约 8 ~ 20 ms** | CPU 执行去马赛克插值计算；**高帧率下留在回调会堵死取流线程**，应切模式 2 |

### 3.2 峰值内存占用估算（以模式 1 + 500 万 Mono8 为例）

- 海康 SDK 内部固定槽位（`SetImageNodeNum(5)`）：`5 × 5 MB = 25 MB`（循环复用，不增长）
- 应用层有界图像队列（容量 `3`）：`3 × 5 MB = 15 MB`
- `RunEngine` 正在测量的当前帧：`1 × 5 MB = 5 MB`
- **全链路恒定峰值：约 45 MB**（只要不漏 `Dispose()`，连续运行 10 万帧内存保持一条直线）。

---

## 4. 三种标准交接模式详解

### 4.1 模式 1：回调内直接深拷贝转算法图（首选）

**核心思想**：回调线程只花 ~0.5ms 把像素深拷贝进 HALCON，立刻归还 SDK 缓存槽，队列里直接流转干净的 `HObject`，让 `HikCamera` 对外彻底屏蔽 SDK 类型。

```text
[SDK 回调线程] e.FrameOut ──GenImage1(~0.5ms)──▶ HObject ──TryAdd──▶ BlockingCollection<HObject>(3)
               └─ finally: e.FrameOut.Dispose() 立刻归还固定槽位

[RunEngine 线程] Take(token) ──▶ 拿到 HObject ──▶ 模板匹配/测量 ──▶ finally: hImage.Dispose()
```

**关键实现要点（C# / MVS V2）**：
- 灰度 `Mono8` 必须用 **`HOperatorSet.GenImage1`**（拷贝内存），**绝不能用 `GenImage1Extern`** 后立刻释放 `e.FrameOut`；
- 队列满时的丢帧策略：
  - **实时预览**：丢最老一帧保最新帧（`TryTake` 弹出最旧帧并立刻 `Dispose()`，再入队新帧）；
  - **产线触发检测**：队列满说明算法严重跟不上节拍，必须记 `Warn` 报警，且被丢弃的那帧必须立刻 `Dispose()`；
- **3 个必须调用 `ClearFrameQueue()` 清空残留旧帧并 `Dispose()` 的时机**：
  1. `CloseCam()` 停止取流之后；
  2. 切换触发模式（连续 ↔ 触发）时；
  3. 启动新一轮连续测量或单帧抓拍之前。

---

### 4.2 模式 2：回调内轻量 `Clone()`，外部做重转换

**核心思想**：把「**快拷贝（~0.5ms）**」留在回调线程，把「**慢算色/解码（10~20ms）**」踢给外部消费线程；**海康固定槽位依然在回调里立刻归还！**

```text
【线程 1：海康 SDK 回调线程（只花 ~0.5ms，绝不堵车）】
  ① 海康固定槽位 ── e.FrameOut.Clone() (非托管→非托管纯拷贝) ──▶ ② 独立非托管副本 cloned
  ③ cloned 的对象引用入队（BlockingCollection<IFrameOut>，入队本身 0 拷贝）
  ④ finally 立刻 e.FrameOut.Dispose()，把固定槽位秒还海康！

【线程 2：RunEngine 消费线程】
  ⑤ Take(token) 取出 cloned
  ⑥ 调 ConvertPixelType(Bayer→RGB，~15ms) ──▶ 临时非托管彩图 converted
  ⑦ 调 GenImageInterleaved ──▶ ③ HALCON 视觉内存（得到 HObject）
  ⑧ finally 释放两个海康非托管对象：converted?.Dispose(); + cloned.Dispose();
  ⑨ 跑 HALCON 算法 → 测完 hImage.Dispose()
```

**注意点**：
- 队列里放的是 **C# 对象引用 `IFrameOut`**（提货单，含 `PixelDataPtr`、宽高、像素格式、帧号），其背后指着 `Clone()` 刚申请的独立非托管原始字节（如 1 字节/像素的原始 Bayer 马赛克数据，拷贝同样仅 ~0.5ms）。
- **代价**：比模式 1 多一次原始字节拷贝，且消费端必须成对管理 `cloned` 与 `converted` 的 `Dispose()`。

---

### 4.3 模式 3：零拷贝借指针（`GenImage1Extern` + 延迟归还）

**核心思想**：回调既不 `Clone()`，也**不归还**固定槽位，直接把原始 `e.FrameOut` 放进队列；消费线程用 `GenImage1Extern` 让 HALCON 直接顺着指针只读海康缓存槽里的像素，**0 字节拷贝**。

```text
[SDK 回调线程] 原始 e.FrameOut 直接入队（暂不 Dispose，固定槽位被借出）

[RunEngine 线程]
  ① Take(token) 拿到 frameOut
  ② HOperatorSet.GenImage1Extern(out hImage, "byte", w, h, frameOut.Image.PixelDataPtr, IntPtr.Zero)
  ③ HALCON 只读海康槽位里的像素完成计算
  ④ 严格按顺序释放：
      先 hImage.Dispose();    // 1. 让 HALCON 彻底松手，不再访问该指针
      再 frameOut.Dispose();  // 2. 归还固定槽位给海康装新图
```

**两个关键限制与风险**：
1. **彩色相机基本做不到真正零拷贝**：相机输出多为 `BayerRG8` 或交错排列的 `RGBRGB...`，而 HALCON 彩色图内部要求 R/G/B 三个独立通道平面（Planar），拆通道必然产生新内存写入；**真正 0 拷贝主要限于黑白 `Mono8`**。
2. **风险极高**：
   - 必须调大 `SetImageNodeNum(10~20)`，否则消费端稍慢就会把槽位借空导致断流丢帧；
   - 一旦释放顺序写反（先还槽位、HALCON 还在读），海康写入下一帧瞬间会出现**「上半张新图 + 下半张旧图」的撕裂花屏**甚至访问冲突闪退。

---

## 5. 采图模式互斥与生命周期纪律

### 5.1 主动取图 vs 回调取图（同一相机严格互斥）
- **主动轮询模式**：`GetImageBuffer(timeout, out frame)` + `FreeImageBuffer(frame)`；
- **回调事件模式**：`FrameGrabedEventEx += OnFrameGrabbed` + 回调内 `e.FrameOut.Dispose()`（必须在 `StartGrabbing()` **之前**注册）；
- **红线**：同一台相机只能选一种，注册了回调就不能再调 `GetImageBuffer`。

### 5.2 回调线程 4 条红线
1. **快进快出**：严禁在回调内执行 HALCON 匹配/拟合、写库、HTTP 通信等耗时操作；
2. **不碰 UI**：严禁在回调内直接操作 WinForms / WPF 控件；
3. **严禁自杀防死锁**：严禁在 `FrameGrabedEvent` / `FrameGrabedEventEx` / 流异常回调内调用 `StopGrabbing()`、`Close()`、`Dispose()`（这些停机调用会等待回调线程退出，必然互相死锁）；
4. **必须 `try/finally` 释放**：使用 `FrameGrabedEventEx` 时无论是否异常都必须执行 `e.FrameOut.Dispose()`。

### 5.3 完整生命周期顺序（开与关严格镜像）
```text
启动链：SDKSystem.Initialize → EnumDevices → CreateDevice → Open → (GigE)GetOptimalPacketSize
        → 配置参数/触发 → SetImageNodeNum(5) → 订阅 FrameGrabedEventEx → StartGrabbing

关闭链：先停消费者 RunEngine.Stop(2000) → StopGrabbing → 解绑 FrameGrabedEventEx
        → ClearFrameQueue（Dispose 全部残留帧）→ Close → device.Dispose → SDKSystem.Finalize
```

---

## 6. 常见反模式与避坑清单

| # | 常见错误写法 | 真实后果 | 正确做法 |
|---|---|---|---|
| 1 | 读 `IImage.PixelData` 拿到 `byte[]` 再转图像 | 每次分配 5~15MB 进 .NET LOH，触发 Full GC 全线卡顿丢帧 | 始终传 `IImage.PixelDataPtr`（`IntPtr`）走非托管直拷 |
| 2 | `GenImage1Extern` 后立刻 `e.FrameOut.Dispose()` | 指针悬空，图像花屏撕裂或直接 Native 闪退 | 回调内归还缓存时必须用拷贝型 **`GenImage1` / `GenImageInterleaved`** |
| 3 | `Clone()` 或 `ConvertPixelType()` 产出的对象不 `Dispose()` | 非托管内存持续泄漏，几分钟内爆内存崩溃 | 所有中间 `IFrameOut` / `IImage` 放 `finally` 显式释放 |
| 4 | 队列满时丢弃新帧/旧帧但忘调 `Dispose()` | HALCON 句柄静默泄漏（`#2106 Out of memory`） | 任何被丢弃的 `HObject` 必须当场 `.Dispose()` |
| 5 | 切换模式或开始测量前不清空队列 | 第一拍拿到几秒前连续模式积压的过期图，导致工件错位 | 停流、切触发模式、新流程启动前统一调用 `ClearFrameQueue()` |
| 6 | 先 `CloseCam()` 再 `engine.Stop()` | 消费者线程访问已销毁设备或队列状态异常 | 永远**先停消费者线程，再停相机取流与关设备** |

---

## 7. 面试高频追问速答

1. **问：「回调里把图像转成 `HObject` 拷贝一次，会不会太耗时、把 GC 搞崩？」**
   - **答**：不会。第一，500 万像素黑白图约 5MB，按内存 10GB/s 拷贝带宽只需 **~0.5ms**，相对几十毫秒的帧间隔和算法耗时可以忽略；第二，我们传的是 `PixelDataPtr` 指针直接从海康 C++ 内存拷进 HALCON C++ 内存，**完全绕开 C# 托管堆和 LOH，不触发 Full GC 抖动**（反例是读 `PixelData` 托管数组）。只要做好 `HObject` 的确定性 `Dispose()`，峰值内存恒定在几十 MB。
2. **问：「如果换成高像素彩色 Bayer 相机，回调里转色来不及怎么办？」**
   - **答**：切到模式 2——把 CPU 去马赛克（`ConvertPixelType`，可能耗时 10~20ms）移出 SDK 回调线程。回调里只做 `e.FrameOut.Clone()`（纯原始字节拷贝 ~0.5ms）入队并立刻归还 SDK 槽位，消费线程取出来再做转色和 `GenImageInterleaved`，用完在 `finally` 里释放 `converted` 和 `cloned`。
3. **问：「为什么不用 `GenImage1Extern` 零拷贝省掉那 0.5ms？」**
   - **答**：第一，彩色交错图进 HALCON 仍需拆 Planar 通道，真正零拷贝主要适用于黑白 `Mono8`；第二，零拷贝要求把 SDK 固定缓存槽一直借到算法算完才能归还，下游一卡就会耗尽缓存池丢帧，且释放顺序稍有失误（先还槽位再释放 `HObject`）就会导致画面撕裂或进程崩溃。常规面阵项目花 0.5ms 换彻底解耦与内存安全，工程性价比高得多。
