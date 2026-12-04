# C# async / await 异步编程知识库

> 本文档整理自 2026-11-20 的学习过程，目标是**用大白话把 async/await 讲透**，然后落到上位机项目里怎么用。
> 读者假设：会用 C# 写同步代码，但一看到 `async` / `await` / `Task` 就心里没底。
>
> 适用场景：WinForms 上位机（.NET Framework 4.8），同样的原理在 WPF / .NET 8 上完全通用。

---

## 0. 一句话总纲

> **`await` 把"干等"变成"先让开，好了再回来"。**
> 它不是"跳过"，是"挂起 + 恢复"。
> 代价是：等待期间你失去了"只有我能操作界面"的独占权，必须自己防重入。

---

## 1. 三个关键词

| 关键词 | 是什么 | 一句话理解 |
|---|---|---|
| `Task` / `Task<T>` | 一个"未来会有结果"的凭证 | 外卖订单号 |
| `async` | 方法上的标记 | "这个方法是分段的，别当成一口气跑完" |
| `await` | 方法里的暂停点 | "这里要等，先把线程还回去" |

`Task<int>` 承诺的**不只是**一个 int，而是三种结局之一：

| 结局 | `await` 处表现为 |
|---|---|
| 成功 | 返回 int 值 |
| 失败 | **重新抛出异常** |
| 取消 | 抛 `OperationCanceledException` |

所以 `await` 不只是"取结果"，它同时是"取异常"的通道。

---

## 2. 最小例子

```csharp
// 定义：返回 Task<int> 表示"将来会给你一个 int"
private static async Task<int> AddAsync(int a, int b)
{
    await Task.Delay(1000);   // 模拟耗时 1 秒的操作
    return a + b;             // 这个值会被装进 Task<int> 里
}

// 调用：await 把 Task<int> 拆开，拿到实际的 int
int result = await AddAsync(1, 2);
Console.WriteLine(result);    // 3
```

改了两处：方法签名加 `async`，调用处加 `await`。就这样。

### 2.1 和同步写法的对比

```csharp
// 同步：界面冻结 3 秒，Windows 显示"未响应"
Thread.Sleep(3000);
lbl_DbStatus.Text = "完成";

// 异步：界面全程可用，3 秒后文字自己变
await Task.Delay(3000);
lbl_DbStatus.Text = "完成";
```

只差一个 `await`，用户体验天壤之别。

---

## 3. 执行流程：await 到底是"让开"还是"跳过"

先纠正一个最常见的误解：**`await` 之后的代码不是"被跳过继续跑"，而是"停住"。**

```csharp
Console.WriteLine("1");
int result = await AddAsync(1, 2);
Console.WriteLine("2");          // ← 这个不会立刻执行
```

实际输出：

```
1
（卡 1 秒，这一秒内 Console.WriteLine("2") 没有执行）
2
```

那"让出线程去干别的"是指什么？——**整个线程被释放，去处理完全不相干的事**（鼠标、重绘、别的按钮）。

### 3.1 餐厅类比

UI 线程 = 一个只有一个服务生的餐厅。

**同步的做法**：

```
客人点菜 → 服务生把单子给厨房
        → 服务生站在厨房门口盯着锅等
        → 这 3 秒里别的桌喊"买单""加碗饭"，全没人应
        → 客人觉得这店死了，Windows 弹"未响应"
```

**await 的做法**：

```
客人点菜 → 服务生把单子给厨房
        → 服务生转身去招呼别的桌
        → 菜好了厨房喊一声，服务生回来端菜
```

**界面不卡的真相不是"变快了"，是"不再傻站着"。**

### 3.2 时间轴

```
UI 线程：点按钮 → "1" → 调 AddAsync → 遇到 await，让出
                    ↓
            这一秒内，UI 线程去处理了：鼠标移动、窗口重绘、另一个按钮点击
                    ↓
            1 秒后，续体排队回 UI 线程 → 打印 "2"
```

被让出去的时间片，跑的是**别人的代码**，不是你这一行的下一句。

---

## 4. 为什么可以有两个 await

示例里出现两个 `await`，它们**不在同一层**：

```
调用方
 │
 ├─ await AddAsync(1, 2)          ← 等"整个方法跑完"，拿到 int
 │
 └─ AddAsync 方法内部
      │
      └─ await Task.Delay(1000)   ← 等"方法里的这一步"，等定时器
```

`await` 后面跟的不是"某个固定东西"，规则只有一条：

> `X` 是 `Task` / `Task<T>` → 就可以 `await X`

`Task.Delay(1000)` 返回 `Task`，能 await；`AddAsync(1,2)` 返回 `Task<int>`，也能 await。

---

## 5. 续体的边界：从 await 到下一个 await

这是最容易搞混的点，一次说清。

**边界 = 从这个 `await` 之后，到下一个 `await`（或方法结尾 `}`）之间的所有代码。**

```csharp
private async Task DemoAsync()
{
    Console.WriteLine("A");        // ← 段 0

    await Task.Delay(1000);        // ← 切割点 ①

    Console.WriteLine("B");        // ← 段 1 开始
    // ...
    // 中间 100 行，全都属于段 1
    // ...
    Console.WriteLine("C");        // ← 段 1 结束

    await Task.Delay(2000);        // ← 切割点 ②

    Console.WriteLine("D");        // ← 段 2
}                                  // ← 方法结束，边界到此为止
```

编译后是三个入口：

```csharp
label0:  /* A */       →  等待，return
label1:  /* B...C */   →  等待，return
label2:  /* D */
```

### 5.1 数量关系

| 方法里有几个 await | 切成几段 |
|---|---|
| 0（会警告 CS1998） | 1 |
| 1 | 2 |
| 3 | 4 |

### 5.2 大括号不切

`if` / `for` / `while` / `switch` 的 `{}` **都不算切割点**，只有 `await` 才切：

```csharp
await Task.Delay(1000);        // 切割点

for (int i = 0; i < 100; i++)  // ← 这些全在同一个段里
{
    if (i % 2 == 0)
        Console.WriteLine(i);
}
```

### 5.3 判断"某行代码会不会在 await 期间跑"

两步：

1. **在不在同一个方法体？**
2. **在不在某个 `await` 之后？**

两个都是"是" → 必须等。否则看它是不是被消息泵调用。

| 代码位置 | await 期间跑不跑 |
|---|---|
| 同一个方法体，`await` 之前 | 已经跑完了（同步执行） |
| 同一个方法体，`await` 之后 | **不跑**，属于续体 |
| 同一个方法体，第二个 `await` 之后 | 不跑，属于第二段 |
| 别的方法体，由消息泵调用 | 跑 |

---

## 6. 底层：await 处方法已经 return 了

`async` 方法会被编译成一个状态机类。简化后：

```csharp
private void MoveNext()
{
    if (state == 0) goto label0;
    if (state == 1) goto label1;

label0:
    var awaiter = Task.Delay(1000).GetAwaiter();
    if (!awaiter.IsCompleted)
    {
        state = 1;
        builder.AwaitUnsafeOnCompleted(ref awaiter, ref this);
        return;                          // ★ 方法在这里就退出了
    }

label1:
    builder.SetResult(a + b);            // ★ 只有被回调时才跑到这里
}
```

注意那个 **`return`**。Task 没完成时，方法**直接结束并返回**，交给调用方的是一个"未完成"的 Task。

`await` 后面的代码没有被"挂起等一会儿"，它只是**暂时没人调用**。等 Task 完成，框架回头调用 `MoveNext()`，`state` 变成 1，才跳进去执行。

### 6.1 局部变量怎么活到下一段

```csharp
await Task.Delay(1000);
int result = 3;
await Task.Delay(1000);
Console.WriteLine(result);    // ← result 怎么还在？
```

因为编译器把局部变量**提升成了状态机的字段**。方法虽然 return 了，状态机对象活在堆上，字段跟着一起活着。

### 6.2 using 包住 await 是安全的

```csharp
using (var conn = new SqlConnection(connStr))
{
    await conn.OpenAsync();      // 切割点
    conn.ExecuteNonQuery();      // 续体，还在 using 块里
}                                 // ← 出块时才 Dispose
```

`using` 被编译成 `try/finally`，状态机会记住"深入到第几层 try"。**续体执行完之后才 Dispose**，连接在整个 await 期间保持打开，不会被提前释放。

---

## 7. 段内是连续执行的：什么时候安全，什么时候不安全

这一节比"边界在哪"更有实战价值。

> **同一个段里的代码，中途不会被别的消息插进来。** 从段头到段尾是一条直线跑下来的。

### 7.1 安全的写法：读-改-写都在同一段

```csharp
int n = _count;        // 读
n = n + 1;             // 算
_count = n;            // 写
// 三行在同一段里，不可能被打断
```

### 7.2 危险的写法：跨 await

```csharp
int n = _count;              // 段 1 读
await Task.Delay(1000);      // ← 让出去了
_count = n + 1;              // 段 2 写，n 可能已经过期
```

如果这 1 秒内别的操作把 `_count` 改成 10，你的 `n + 1` 会把它抹掉 —— 这叫**丢失更新（lost update）**。

```
时间 ──────────────────────────────────────────→

UI线程  [A 读 count=0] [A await 让出]
                          ↓
                        [B 点进来] [B 写 count=10] [B 完成]
                                        ↓
                                   [A 续体回来] [A 写 count=1]
                                                  ↑ B 写的 10 被抹掉
```

### 7.3 规则

> **需要原子性的"读-改-写"，不要跨 `await`。**

真需要跨段保护时，用 `SemaphoreSlim`（`lock` 在 async 方法里不能用，编译器报 CS1996）：

```csharp
private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

private async void btn_A_Click(object sender, EventArgs e)
{
    await _gate.WaitAsync();
    try
    {
        await Task.Run(() => 耗时的活());
    }
    finally
    {
        _gate.Release();
    }
}
```

---

## 8. await 期间，UI 线程在干什么

**凡是会往 UI 消息队列里投东西的操作，都能跑。**

| 能跑 | 例子 |
|---|---|
| 用户输入 | 点按钮、敲键盘、鼠标悬停/滚轮/拖动 |
| 重绘 | 窗口拖动、被遮挡后恢复、最小化还原 |
| 定时器 | `System.Windows.Forms.Timer.Tick` |
| 投递的委托 | 别的线程 `BeginInvoke` / `Invoke` 过来的 |
| 已完成的续体 | 另一个 `await` 的 Task 完成了，续体排队回 UI 线程 |
| 模态窗口 | `MessageBox.Show`（内部有自己的嵌套消息泵） |

**不跑**：没有人调用的普通方法、你自己 `await` 之后的代码。

### 8.1 单线程交错 ≠ 多线程并发

这个区分很重要：

| | 真并发（两个线程） | 单线程交错（本项目） |
|---|---|---|
| 数据会坏吗 | 会，可能写出撕裂值 | **不会**，同一时刻只有一个执行流在跑 |
| 问题性质 | 内存级竞态 | **逻辑时序错乱** |
| 怎么防 | `lock`、`Interlocked`、并发集合 | 状态标志、`SemaphoreSlim`、数据库事务 |

**因为只有一条线程，`lock` 完全防不住重入**——同一线程可以重复进入自己的 lock。

---

## 9. 重入风险与三种防御

```csharp
private async void btn_TestDb_Click(object sender, EventArgs e)
{
    await Task.Run(() => ConnectWithRetry(...));   // 假设要等 28 秒
}
```

这 28 秒里，用户可以**再点 5 次**。三个后果：重复执行、控件已释放、关闭流程打架。

### 9.1 防御一：禁用控件（最有效）

```csharp
btn_TestDb.Enabled = false;
try
{
    await Task.Run(() => ConnectWithRetry(...));
}
finally
{
    btn_TestDb.Enabled = true;      // 放 finally 里，异常也能恢复
}
```

按钮变灰同时是给操作工的视觉提示：**正在处理，别催**。

### 9.2 防御二：判断控件是否还活着

```csharp
if (lbl_DbStatus.IsDisposed || !IsHandleCreated)
    return;
lbl_DbStatus.Text = "已连接";
```

参考 `Helper/LogHelper.cs:121` 的 `if (_listView.IsDisposed) return;`，同一个思路。

### 9.3 防御三：取消令牌

`btn.Enabled` 挡不住"用户点关闭"。要能中断，得让耗时方法接受 `CancellationToken`：

```csharp
// 原来无法取消
Thread.Sleep(intervalMs);

// 可以取消
Task.Delay(intervalMs, token).Wait();
if (token.IsCancellationRequested) return OperationResult.CreateFailResult("已取消");
```

---

## 10. 异常怎么走

### 10.1 方法内部 catch 住了，await 处就不会抛

```csharp
async Task<int> FooAsync()
{
    try   { return await DoSomethingAsync(); }
    catch { return -1; }          // 吃掉，Task 正常完成
}

int r = await FooAsync();          // 不抛，r = -1
```

异常还是会从 `await` 出来的三种情况：

1. **catch 的类型没对上** —— `catch (SqlException)` 抓不住 `NullReferenceException`
2. **写了 `throw;`** —— 重新抛出
3. **catch 块里又抛了新异常**

### 10.2 为什么不要用 .Result

```csharp
// .Result：抛 AggregateException，真异常埋在 InnerException
try { int r = AddAsync(1, 0).Result; }
catch (AggregateException ae) { Exception real = ae.InnerException; }

// await：直接抛原始异常，类型、消息、栈都对
try { int r = await AddAsync(1, 0); }
catch (DivideByZeroException ex) { }
```

### 10.3 .Result 的死锁

```
UI 线程：  FooAsync().Result
              ↓ 阻塞，等 Task 完成
              ↓ 但 Task 完成后，await 的续体要回 UI 线程才能继续
              ↓ UI 线程正被 .Result 占着
              ↓ 互相等待 → 永久卡死
```

不报错、不崩溃，就是界面冻住。本机可能不复现，客户机器上才炸。**永远不要用 `.Result` / `.Wait()`。**

---

## 11. 规则清单

**① 返回值只能是三种**

| 写法 | 含义 | 用在哪 |
|---|---|---|
| `async Task` | 无返回值 | 大多数异步方法 |
| `async Task<T>` | 返回 T | 需要拿结果时 |
| `async void` | 无法被 await，**异常无法 catch** | **只能**用于事件处理器 |

`async void` 只给 `btn_Click`、`Form_Load` 这类签名由框架定死的方法用，且**必须全包 try-catch**，否则异常直接崩进程。

**② 方法名加 `Async` 后缀** —— `ConnectWithRetryAsync`、`SaveAsync`。看到后缀就知道要 await。

**③ 一路 async 上去** —— 不要在同步方法里硬等异步结果。

**④ 别滥用 Task.Run**

| 情况 | 要不要包 Task.Run |
|---|---|
| 调用的是同步阻塞方法（`conn.Open()`、`Thread.Sleep`、HALCON 算子、串口） | **要** |
| 方法本身已经是 async（`OpenAsync()`、`ReadAsync()`） | **不要**，它自己就会让出 |

**⑤ 别用 `new Thread`** —— `Task.Run` 有返回值、有异常传播、不用手写 `Invoke`。

---

## 12. 什么时候该用，什么时候别用

**该用**：操作要花时间（连数据库、跑视觉算法、读写文件、等网络回复），并且这期间用户可能想干别的。

**不必用**：操作只要几毫秒（改个变量、设个属性、判断个条件）。

**判断标准**：这段代码跑起来，用户会不会觉得"卡了"？会 → 异步；不会 → 同步。

---

## 13. 落到本项目：启动自检

```csharp
private async void FormMain_Shown(object sender, EventArgs e)
{
    try
    {
        lbl_DbStatus.Text = "数据库：连接中…";

        OperationResult r = await Task.Run(() =>
            SqlServerConnector.ConnectWithRetry(DbConfig.ConnStr, 6, 2000, _logHelper));

        // 这一行已经回到 UI 线程，可以直接改控件
        lbl_DbStatus.Text = r.IsSuccess ? "数据库：已连接" : "数据库：断开";
        lbl_DbStatus.ForeColor = r.IsSuccess ? Color.Green : Color.Red;
    }
    catch (Exception ex)     // async void 必须全包，这是保命不是可选
    {
        _logHelper.Error("启动自检异常：" + ex.Message);
    }
}
```

四个要点：

1. 用 `Shown` 而不是 `Load`（`Load` 时窗口还没画出来，await 之前的同步部分仍然阻塞）
2. `Task.Run` 包同步方法，`await` 负责回到 UI 线程
3. `async void` 必须有 try-catch
4. 连不上不阻塞界面，只改状态栏 + 记日志

**更省事的做法**：启动自检根本不需要用户等，那就别放按钮点击里，放 `Shown` 里后台跑，用户只看到"界面秒开、状态栏在变"。这样第 9 节说的重入问题自然消失——因为没有任何操作需要用户干等。

---

## 14. 一页速查

| 问题 | 答案 |
|---|---|
| `await` 是跳过还是停住？ | **停住**。方法挂起，线程还回去 |
| 续体边界在哪？ | 这个 `await` 之后 → 下一个 `await` 或方法 `}` |
| 段内会被别的消息打断吗？ | **不会**，段内连续执行 |
| await 期间 UI 线程在干嘛？ | 处理消息队列里的东西（点击、重绘、定时器） |
| 跨 await 的读-改-写安全吗？ | **不安全**，会丢失更新 |
| 能用 lock 保护吗？ | **不能**（CS1996），用 `SemaphoreSlim` |
| 方法内 catch 了，await 还抛吗？ | 不抛（除非类型没对上 / 重新抛 / catch 里又炸） |
| `.Result` 能用吗？ | **永远不要**，会死锁 |
| `async void` 能用吗？ | 只在事件处理器里，且必须全包 try-catch |
| 什么时候要 `Task.Run`？ | 调用同步阻塞方法时；async 方法本身不用 |

---

## 附：一句话记住

**`Task` 是订单号，`await` 是"回家等"，回来之后接着做"拿到结果之后的那一步"。中间这段时间，服务生去招呼别的桌了——所以别人可能动了你的桌子，得自己看着。**
