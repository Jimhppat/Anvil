# Anvil

架构和当前进度见 [Docs/Architecture/overview.md](Docs/Architecture/overview.md)，协作约束见 [AGENTS.md](AGENTS.md)。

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
