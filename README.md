# Anvil

## 文档入口

| 文档 | 说明 |
|---|---|
| [架构与当前进度](Docs/Architecture/overview.md) | 六边形架构边界与模块进度 |
| [硬件连接模块设计](Docs/Modules/connectivity.md) | 连接内核状态机与串口 / TCP 通道设计 |
| [硬件连接 — 前端（UI）对接说明](Docs/Modules/connectivity-ui.md) | 前端组接入 `IConnection` 的字段、状态按钮、线程与无硬件 Mock 指南 |
| [开发与协作约束](AGENTS.md) | 架构红线、代码规范与文档规矩 |

## 代码放哪

| 目录 | 内容 |
|---|---|
| `src/Anvil.Kernel` | 核心层 |
| `src/Anvil.Hardware` | 硬件适配层（串口 / RS-485 与 TCP 通用字节流通道） |
| `tests/Anvil.Kernel.Tests` | 核心层单元测试（xUnit） |
| `tests/Anvil.Hardware.Tests` | 硬件适配层单元测试（xUnit） |

## 构建和测试

需要 .NET 10 SDK，在仓库根目录执行：

```powershell
dotnet build
dotnet test
```
