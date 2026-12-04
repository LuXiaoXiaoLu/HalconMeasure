# PLC 触发模式上位机通信设计（下个项目基线）

> 本文档沉淀自「Measure.Halcon.Demo」的通信重构讨论，供下一个上位机项目直接照做。
> **已定决策：上位机做 TCP Client，PLC 做 Server，交互方式为 PLC 触发式。**
>
> 📋 **第 11 节「下个项目优化项」已并入 → [知识库-项目优化清单.md](./知识库-项目优化清单.md)**（编号映射见该文件 §12.2）
> 本文保留原始记录，跨模块的优先级排序与实施顺序以优化清单为准。
>
> 🔌 **信号该走 IO 还是 TCP → [知识库-设备信号通道分配.md](./知识库-设备信号通道分配.md)**（本文讲通信层实现，那份讲通道选型）

---

## 0. 决策摘要

| 项目 | 决策 |
|---|---|
| TCP 角色 | **上位机 = Client**（主动 Connect），PLC = Server |
| 交互模式 | **PLC 触发**：PLC 发触发 → 上位机测量 → 回结果 → PLC 放行/剔除 |
| 应用层 ACK | **不做**（TCP 已可靠，触发/结果天然配对） |
| 线程数 | 2 条：通信线程 + 图像线程，中间两个队列 |
| 安全兜底 | 心跳 + PLC 侧超时 → 停线（fail-safe） |

---

## 1. 为什么选 Client

1. **重连可控（最重要）**
   Client 持有目标地址，断线后可自行定时重试；Server 只能阻塞在 `Accept()` 被动等待，没有主动权。
2. **与标准工业协议的角色一致**
   Modbus TCP（上位机为 Master）、西门子 S7、OPC UA —— 上位机全部是 Client。现在按 Client 设计，将来换协议不用重构通信层。
3. **网络配置更省心**
   防火墙通常放行出站、拦截入站；上位机 IP 变动（DHCP）也不影响，因为 PLC 无需记录上位机地址。

**被迫做 Server 的三种情况**（此时无选择，配合 PLC）：
- PLC 程序固定只能当 Client（部分老 PLC 的 socket 库限制）
- 一台 PC 接多台 PLC，且这些 PLC 都是 Client
- PLC 侧程序不可修改

> **项目启动第一件事**：问电气工程师 / PLC 厂商三件事 —— ① 角色（Client/Server）② 端口号 ③ 是否支持多连接。
> **绝对不能出现两边都做 Server**，那样 TCP 三次握手永远建立不了，现场表现为 `connect` 超时 / `SYN_SENT`。

---

## 2. 线程模型：两线程 + 两队列

```
PLC ──触发──▶ 通信线程 ──入队──▶ 触发队列 ──取──▶ 图像线程
                   ▲                                    │
                   └──── 结果队列 ◀────── 结果入队 ──────┘
                   │
                   └──结果──▶ PLC
```

| 角色 | 职责 | 铁律 |
|---|---|---|
| **通信线程** | 收触发、发结果、发心跳、维护连接、重连 | **唯一操作 socket 的线程** |
| **图像线程** | 从触发队列取任务 → 采图 → 算法 → 结果入队 | 不碰 socket、不阻塞在 IO 上 |
| 触发队列 | `BlockingCollection<TriggerInfo>`，容量 3~5 | 只缓冲突发连击 |
| 结果队列 | `BlockingCollection<Result>`，容量 3~5 | 图像线程 `Add` 永不阻塞 |

**为什么必须两个线程**（合并会出三个问题）：
1. 算法跑 CPU 时（HALCON 匹配常 100~300ms）收不到触发，信号堆在内核缓冲区，PLC 侧超时；
2. 心跳中断超时，PLC 误判上位机失联 → 误停线；
3. 响应延迟累加，`收触发→拍照→算法→回结果` 全程串行。

> 单线程仅适用于「算法 < 10ms + 短连接 + 原型阶段」，真实产线不推荐。

---

## 3. 通信线程：必须写成「事件循环」

> ⚠️ **本节是简化版（L2.5 轮询式事件循环）**，用 `sock.Available > 0` + `Sleep(1)` 空转。
> 它能工作，但 CPU 空转、加事件源要改循环体。
> **下个项目请用 `知识库-L3事件循环框架.md` 第 4 节的 `Task.WhenAny` + `Channel<T>` 版本**，
> 本节保留作为「最小可行实现」参考。

**不能**用「阻塞 Receive 等某个东西」的写法——那样其余三件事全部停摆。

```csharp
private void EventLoop(Socket sock, CancellationToken token)
{
    var rx = new byte[4096];
    var sb = new StringBuilder();          // 累积缓冲，处理粘包/半包
    var lastSend = DateTime.UtcNow;

    while (!token.IsCancellationRequested)
    {
        // ① 收触发：非阻塞（Available > 0 才读）
        if (sock.Available > 0)
        {
            int n = sock.Receive(rx);
            if (n == 0) throw new IOException("对端关闭");
            sb.Append(Encoding.ASCII.GetString(rx, 0, n));

            foreach (var frame in ExtractFrames(sb))
                HandleTrigger(frame);       // 解析后 Add 到触发队列
        }

        // ② 发结果：非阻塞取，有就发
        while (_resultQueue.TryTake(out var result))
        {
            sock.Send(Encoding.ASCII.GetBytes(FormatResult(result)));
            lastSend = DateTime.UtcNow;
        }

        // ③ 发心跳：距上次发送超过 200ms 就补一帧
        if ((DateTime.UtcNow - lastSend).TotalMilliseconds > 200)
        {
            sock.Send(Encoding.ASCII.GetBytes("###H,0***"));
            lastSend = DateTime.UtcNow;
        }

        // ④ 防空转（一圈几十微秒即可）
        Thread.Sleep(1);
    }
}
```

**帧切分（防粘包/半包）**：TCP 是字节流，不保证一次 `Receive` 正好一条完整帧。

```csharp
private static List<string> ExtractFrames(StringBuilder sb)
{
    var list = new List<string>();
    while (true)
    {
        string s = sb.ToString();
        int start = s.IndexOf("###", StringComparison.Ordinal);
        int end   = s.IndexOf("***", StringComparison.Ordinal);
        if (start < 0 || end < 0 || end < start) break;

        list.Add(s.Substring(start + 3, end - start - 3));
        sb.Remove(0, end + 3);
    }
    return list;
}
```

---

## 4. 帧协议

统一用 `###` 开头、`***` 结尾定界，ASCII 编码，**逗号分隔字段，不含中文**。

| 类型 | 格式 | 示例 |
|---|---|---|
| 触发（PLC→PC） | `###T,{workpieceId}***` | `###T,1024***` |
| 结果（PC→PLC） | `###R,{id},{isOk},{row},{col},{angle}***` | `###R,1024,1,430.030,322.006,-0.028***` |
| 心跳（PC→PLC） | `###H,0***` | `###H,0***` |

**关键约定：**

1. **`workpieceId` 必须原样回传**。这是触发与结果的配对依据，也是替代 ACK 的核心。
2. **测量失败也必须回结果**，用 `isOk=0` 表示，**绝不能沉默**。否则 PLC 会一直等，直到超时才报警——比收到一个明确的 NG 更糟。
3. 数值用固定小数位（如 `F3`），避免浮点字符串长度漂移。
4. 全程 ASCII，两边 encoding 必须一致。

---

## 5. 应用层 ACK：触发模式下不需要

**连续采图模式**（上位机主动推结果）里，ACK 是用来确认"这帧送到了"。
**触发模式**里，请求-响应天然配对：

```
PLC 发 ###T,1024***  →  上位机回 ###R,1024,...***
                        （同一个 id，就是对这次触发的应答）
```

再加上 **TCP 本身保证不丢、不乱序**，应用层 ACK 是冗余的，只会多一个往返、拖慢节拍。

ACK 只在需要确认「**业务已处理**」（写库完成、气缸已动作）时才必要，而不是确认"字节到达"。

| 机制 | 连续模式 | 触发模式 |
|---|---|---|
| 应用层 ACK | 需要 | **省略** |
| 序号 seq | 用于匹配 ACK | 改用 `workpieceId` 配对 |
| 超时重发 | 3 次 | 不重发，让 PLC 超时报警 |
| 心跳 | 可选 | **必须** |

---

## 6. 断线重连（Client 的核心价值）

```csharp
public void Run(CancellationToken token)
{
    while (!token.IsCancellationRequested)
    {
        using (var client = new TcpClient())
        {
            try
            {
                client.Connect(IPAddress.Parse(_ip), _port);
                client.Client.ReceiveTimeout = 500;
                IsConnected = true;
                _log.Info($"PLC 已连接 {_ip}:{_port}");

                EventLoop(client.Client, token);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.Warn($"连接断开：{ex.Message}，2 秒后重连");
            }
            finally
            {
                IsConnected = false;
            }
        }
        token.WaitHandle.WaitOne(2000);        // 重连间隔
    }
}
```

要点：
- `using` 包住 `TcpClient`，每轮重建，避免脏 socket；
- 任何异常都只记 Warn 后继续循环，**不要退出线程**；
- 重连间隔 1~2 秒，别用 10ms 疯狂重连；
- `IsConnected` 供上层（UI / 发送入口）判断，未连接时直接丢弃数据，不进队列。

---

## 7. fail-safe：通信失败时谁负责

**核心原则：放行决策在 PLC + 执行机构，不在上位机跑多快。**

工件是物理流动的（传送带、气缸、挡停器），上位机线程停不停，工件都在走。

| 角色 | 责任 |
|---|---|
| 图像线程 | 全速测量，产出结果，不关心通信 |
| 通信线程 | 发结果 + 心跳、失败报警、维护连接状态 |
| **PLC 程序** | 收结果 → 放行/剔除；**心跳超时 → 停线 / 拒绝放行** |
| 执行机构 | 挡停、剔除、报警灯 |
| 操作员 | 看报警、处理异常、复位 |

- 通信失败时，上位机**报警**（日志 Fail + 界面告警），但**图像线程继续跑**——故障恢复后能立刻接上节拍；停下反而让恢复更慢。
- PLC 侧必须实现**心跳超时判定**（上位机每 200ms 发心跳，PLC 超过 500~1000ms 未收到任何帧即判失联）。
- 不能靠"让上位机变慢"来阻止工件——那是机械机构的职责。

---

## 8. 关键参数建议

| 参数 | 建议值 | 说明 |
|---|---|---|
| `ReceiveTimeout` | 500ms | PLC 正常响应 10~100ms，3 秒太长会拖垮节拍 |
| 心跳间隔 | 200ms | 有结果就不用心跳，`lastSend` 判断即可 |
| PLC 心跳超时 | 500~1000ms | 至少 2.5 倍心跳间隔 |
| 触发队列容量 | 3~5 | 只缓冲突发连击 |
| 结果队列容量 | 3~5 | 图像线程 `Add` 不能阻塞 |
| 重连间隔 | 1~2s | 别用毫秒级狂重连 |
| TCP `NoDelay` | `true` | 小帧通信关掉 Nagle，降低延迟 |

---

## 9. 防坑清单

1. **两边都做 Server** → TCP 永远连不上，表现为 connect 超时。
2. **通信线程阻塞在 Receive** → 心跳断、结果发不出，PLC 判失联。
3. **把连续模式的 ACK 直接搬到触发模式** → 多余往返，拖慢节拍，还容易因"迟到 ACK"误判。
4. **测量失败不回结果** → PLC 干等到超时，比回 NG 更糟。
5. **忘了 `workpieceId`** → 触发和结果无法配对，多工件时彻底乱套。
6. **用 `StringBuilder` 累积却不切帧** → 粘包时一帧都解析不出来。
7. **无界队列** → 内存无限涨；有界又用阻塞 `Add` → 图像线程被拖慢。触发模式下容量 3~5 足够，配合 `TryAdd` 丢弃。
8. **`IsConnected` 不加** → 断线期间仍在生产、重连后补发过期数据。
9. **`Dispose` 缺失** → socket / 队列 / 定时器句柄泄漏，反复启停时暴露。
10. **中文进协议** → 编码不一致就乱码，协议层坚持 ASCII 数字与英文。

---

## 10. 与 Measure.Halcon.Demo 的差异对照

| 维度 | 旧项目（Demo） | 新项目（本方案） |
|---|---|---|
| TCP 角色 | Server（`Bind` + `Accept`） | **Client（`Connect` + 重连循环）** |
| 交互 | 连续采图，主动推结果 | **PLC 触发，请求-响应** |
| 线程 | 通信线程 + `RunEngine` | 通信线程 + 图像线程（同构） |
| 队列 | 单槽 `_pending` → `BlockingCollection(50)` | 两个 `BlockingCollection(3~5)` |
| ACK | 有（seq 校验 + 重发 3 次） | **无**（id 配对） |
| 心跳 | 无 | **有（200ms）** |
| 安全兜底 | 无 | **PLC 心跳超时停线** |
| 通信线程模型 | 阻塞发送 + 阻塞等 ACK | **非阻塞事件循环** |

---

## 11. 下个项目优化项（Demo 已识别、本期不修）

> 这里记录的是「已经在 Demo 里暴露、但按当时环境（WinForms + .NET Framework 4.8 + 教学项目）
> 不值得投入」的项。下个项目（WPF + .NET 8 + Client + 触发式）按此表逐条落实。

| # | 优化项 | 触发原因（Demo 实际表现） | 建议做法 | 优先级 |
|---|---|---|---|---|
| 1 | **连接代次（generation）校验** | 断线重连后 `_resultQueue` 里残留上一批工件的结果，新连接一建就立刻发出去，PLC 收到错位数据。Demo 用 `while (_resultQueue.TryTake(out _))` 临时兜住，但清空那一瞬引擎仍可能 `SendData` 补进来一条 | 每次 `Accept`/`Connect` 成功后 `generation++`；结果入队时带上当时的代次，发送前比对，过期代次直接丢弃并计数 | **高** |
| 2 | **心跳序号语义** | Demo 里 `int state = 0` 是 `Accept` 之后的局部变量，重连归零；且只在 0/1 之间翻转，无法表达「丢了几拍」 | 改单调递增计数并提到连接级别；若 PLC 只做心跳存活判定，直接省略序号用 `###H,0***` 更省事 | 中 |
| 3 | **通信线程改真事件循环** | Demo 是 `conn.Available > 0` + `Thread.Sleep(1)` 轮询（L2.5），空闲时每秒空转 60+ 次，心跳周期有 15.6ms 抖动 | 按 `知识库-L3事件循环框架.md` 第 4 节，改 `Task.WhenAny` + `Channel<T>` | **高** |
| 4 | **日志异步化** | `LogHelper` 走 Serilog 同步 File sink，日志落盘跑在通信线程/引擎线程上；高频时磁盘 I/O 直接拖节拍 | 包一层 `Serilog.Sinks.Async`（内部即「有界队列 + 后台写线程」），并给 UI 侧日志做攒批/限流 | 中 |
| 5 | **结果落库线程** | Demo 完全没有持久化，`FindInfo` 只 `SendData` 发走 + 写日志，出问题无法追溯 | 独立 Storage 线程，有界队列 + 批量事务（攒 200 条或 500ms 提交一次），失败不停线 | 中 |
| 6 | **采集与算法线程分离** | 引擎线程内同步 `GrabImage` + `process`，HALCON 匹配 100~300ms 期间占满引擎线程；同时「连续采图」另有一条 `GrabImageThread`，两套采集路径职责重叠 | 统一为「一条采集线程 → 图像队列 → 消费方按需取」，算法跑 worker，显示和测量吃同一队列 | 中 |
| 7 | **心跳与 fail-safe 完整闭环** | Demo 只做了上位机单向发心跳；PLC 侧是否实现超时判定未知，等于安全兜底只做了一半 | PLC 程序实现看门狗：超 500~1000ms 未收到任何帧 → 停线 / 拒绝放行。见本文第 7 节 | **高** |

### 附：断开的两条发现路径（易错点）

TCP 连接断开有两种被发现的方式，**不要以为所有断开都会走到 `Receive` 返回 0**：

| 对端行为 | 本端如何发现 |
|---|---|
| 优雅关闭（发 FIN） | `Receive` 返回 **0** |
| 异常关闭（发 RST）、断电、拔网线 | `Send` 抛 **SocketException**（10053 `ConnectionAborted` / 10054 `ConnectionReset`） |

加了心跳之后 `Send` 变周期性动作，断开会在几百毫秒内暴露——这正是心跳的价值，不是副作用。
但这类「对端走了」的异常属于**可预期事件**，日志应记 Warn，不要和真正的故障一起报 Error 带堆栈。

```csharp
catch (SocketException ex) when (
    ex.SocketErrorCode == SocketError.ConnectionReset ||
    ex.SocketErrorCode == SocketError.ConnectionAborted ||
    ex.SocketErrorCode == SocketError.Shutdown ||
    ex.SocketErrorCode == SocketError.NetworkReset ||
    ex.SocketErrorCode == SocketError.NotConnected)
{
    log.Warn("PLC 断开连接（" + ex.SocketErrorCode + "），等待重连");
}
```
