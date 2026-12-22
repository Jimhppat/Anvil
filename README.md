# Anvil

## 文档入口

| 文档 | 说明 |
|---|---|
| [架构与当前进度](Docs/Architecture/overview.md) | 六边形架构边界与模块进度 |
| [物理拓扑与控制组模块设计](Docs/Modules/topology.md) | 六层静态物理拓扑、静态控制组、单节点动态启停与 SQLite + Dapper 持久化设计 |
| [物理拓扑与控制组 — 前端（UI）对接说明](Docs/Modules/topology-ui.md) | UI 组接入 `IProjectTopologyService` 与控制组可视化分配草稿器的完整指南 |
| [硬件连接模块设计](Docs/Modules/connectivity.md) | 连接内核状态机与串口 / TCP 通道设计 |
| [硬件连接 — 前端（UI）对接说明](Docs/Modules/connectivity-ui.md) | 前端组接入 `IConnection` 的字段、状态按钮、线程与无硬件 Mock 指南 |
| [开发与协作约束](AGENTS.md) | 架构红线、代码规范与文档规矩 |

## 代码放哪

| 目录 | 内容 |
|---|---|
| `src/Anvil.Kernel` | 核心层（连接控制、静态物理拓扑、静态控制组与单节点动态启停） |
| `src/Anvil.Application` | 应用门面层（面向 UI 组的项目拓扑门面接口与控制组可视化分配草稿器，零外部依赖） |
| `src/Anvil.Persistence` | 持久化适配层（基于 SQLite + Dapper 的拓扑、控制组、禁用状态存储与门面实现） |
| `src/Anvil.Hardware` | 硬件适配层（串口 / RS-485 与 TCP 通用字节流通道） |
| `tests/Anvil.Kernel.Tests` | 核心层单元测试（xUnit） |
| `tests/Anvil.Application.Tests` | 应用门面与控制组草稿器单元测试（xUnit） |
| `tests/Anvil.Persistence.Tests` | 持久化适配层与端到端门面单元测试（xUnit） |
| `tests/Anvil.Hardware.Tests` | 硬件适配层单元测试（xUnit） |

## 构建和测试

需要 .NET 10 SDK，在仓库根目录执行：

```powershell
dotnet build
dotnet test
```
