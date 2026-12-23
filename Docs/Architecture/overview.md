# Anvil 架构

## 1. 核心是什么

核心（`Anvil.Kernel`）相当于电脑的 CPU。

CPU 不管主板上插的是什么设备，只规定接口，谁按接口接进来，它就能带动谁。Anvil 的核心也一样：**不认识具体硬件，只定接口和规则。**

## 2. 核心的规则

1. **核心不依赖外部。** 外部按核心定的接口接进来。
2. **换硬件时，核心的代码不用改。** 如果要改，说明这段代码放错了地方。

这就是六边形架构：核心在中间，外部通过接口接入。

## 3. 核心现在有什么

| 功能 | 进度 |
|---|---|
| [硬件连接](../Modules/connectivity.md) | 核心层与串口/TCP 通用通道已实现；[前端（UI）对接说明](../Modules/connectivity-ui.md) 已就绪 |
| [物理拓扑与控制组](../Modules/topology.md) | 核心层、UI 应用门面与分配草稿器（`Anvil.Application`）、SQLite + Dapper 持久化均已实现；[前端（UI）对接说明](../Modules/topology-ui.md) 已就绪 |
| [通道映射](../Modules/channel-mapping.md) | 核心层（`Anvil.Kernel.ChannelMapping`）与 SQLite + Dapper 持久化适配层（`Anvil.Persistence`）已实现；UI 配置草稿待接入 |

## 4. 技术

.NET 10、C# 14。
