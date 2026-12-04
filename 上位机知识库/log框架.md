# 2026-11-10

> 📋 **本文结论已全部转成优化项 → [知识库-项目优化清单.md](./知识库-项目优化清单.md) 第 4 章（L1~L9）**
> 核心一条是 **L1：`OperationResult` 与日志框架解耦**。本文保留原始调研过程，不删。

## 调研：OperationResult 当日志核心 是否主流（决定下一个项目框架）

现状（已读 LogHelper.cs / OperationResult.cs）：Serilog 写文件 + `OperationResult{IsSuccess,Msg,Error}` 当核心数据 + `LogHelper.Result/Fail` 按 `Error!=null` 推导级别 + ListView 刷界面。

结论：**不是主流，但比大量上位机（File.AppendAllText 纯文本）已经好**。它把「Result 模式（业务结果传递）」和「日志（事件记录）」两个关注点合并了。

主流做法（Prism/.NET/半导体）：
1. **抽象**：`Microsoft.Extensions.Logging.ILogger<T>`（DI 注入），后端可换 Serilog/NLog/Seq/AppInsights。Prism 8 之前用 `ILoggerFacade`，**8 之后官方改为直接用 MEL 的 ILogger**。
2. **结构化日志**：`_logger.LogInformation("模板加载 {ModelName} 耗时 {ElapsedMs}", name, ms)`，字段可查询，不写 `$"..."` 内插（会破坏结构）。
3. **级别由调用点显式选**（LogInfo/Warn/Error），不从结果对象推导；异常作第一个参数传。
4. **Scope**（BeginScope）带上下文字段（LotId/WaferId/Recipe/CorrelationId）。

半导体（SECS/GEM，SEMI E30/E5/E10）特殊性：
- 日志本质是「事件数据」，不是自由文本，要能被 MES 消费。
- 关键概念：Collection Events(CEID/S6F11)、Alarms(S5F1, 有 severity)、Trace Data(VID/S6F1)、Equipment Constants(ECID)、设备状态机(E10)。
- 每条必须带：时间戳 + 设备ID + Recipe + Lot/Wafer 标识 + Alarm Code + severity → 可追溯。
- OperationResult 只有 Msg+Error，没有 Code、没有结构化字段 → 塞不进。印证之前「加 Code 字段 + 三分类」的建议。

给下一个项目的方向：
- 业务层保留 Result 模式（传递成败+错误码），但**不当日志载体**。
- 日志层 `ILogger<T>` + Serilog，业务结果只作日志事件的「输入字段之一」。
- 半导体再加一层：关键事件映射成 GEM 的 CEID/alarm，日志和 GEM 上报共用一个「事件定义表」。

当前项目不用重构（够用），这是「下一个项目」的决策。
