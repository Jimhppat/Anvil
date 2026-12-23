# 通道映射模块设计

| 项 | 内容 |
|---|---|
| 状态 | 核心层（`Anvil.Kernel.ChannelMapping`）与 SQLite + Dapper 持久化适配层（`Anvil.Persistence`）均已实现并通过单元测试；UI 配置草稿层待后续接入 |
| 日期 | 2026-12-22 |
| 技术栈 | .NET 10 / C# 14 |
| 架构 | 六边形架构（核心静态只读映射 + 运行期泛型装配 + 独立 SQLite 持久化适配层） |

---

## 1. 模块定位与架构解耦

这个模块用来把单个项目的**物理拓扑节点**（见 [物理拓扑与控制组](topology.md)）和该项目配置的**逻辑通道**建立静态映射关系。

核心设计只解决一件事：**让内核能在运行期拿到物理硬件的通道，同时完全不认识任何具体硬件。**

- **通道的定位**：这里映射的不是狭义的“串口/网口线”（底层连接通断由 [硬件连接模块](connectivity.md) 管理），而是暴露给拓扑节点使用的**逻辑通道端点**——背后既可以是一条独立通讯管道，也可以是共享总线/采集卡上的某一路测控端点。
- **两段式解耦**：
  1. **静态配置期（`ChannelMap`）**：内核只认识 [`TopologyAddress`](../../src/Anvil.Kernel/Topology/TopologyAddress.cs) 和不透明的 `ChannelId`，不存 COM 口、IP、从站号、物理通道号或显示名称。换硬件时核心层一行不改。
  2. **运行装配期（`BoundChannelMap<TChannel>`）**：打开项目时由启动程序调用 `ChannelMap.Bind(...)`，把外层（`Anvil.Hardware`）创建好的真实通道实例一次性灌进来，生成按 `FlatIndex` 铺平的只读无锁运行映射表。

```mermaid
flowchart LR
    subgraph Kernel["Anvil.Kernel.ChannelMapping（不认识硬件）"]
        Builder["ChannelMapBuilder<br/>校验节点 / 去重 / 256上限"]
        Map["ChannelMap（纯静态只读）<br/>正向：节点 → ChannelId 列表<br/>反向：ChannelId → 共享节点列表"]
        Bound["BoundChannelMap&lt;TChannel&gt;<br/>运行期无锁直达通道实例"]
        Builder -->|Build| Map
        Map -->|Bind 注入解析器| Bound
    end

    Persist["Anvil.Persistence（SQLite + Dapper）<br/>project_channels + project_channel_mappings<br/>支持停机覆盖保存，WAL 快照一致读取"]
    Host["启动程序 + Anvil.Hardware<br/>按项目配置实例化物理通道<br/>提供 ChannelId → TChannel"]

    Persist -->|存取| Map
    Host -->|装配| Bound
```

---

## 2. 核心规则与底线

1. **绑定单棵项目拓扑树，不跨项目**：一个项目对应一套物理通道配置和一张静态 `ChannelMap`，且严禁将项目根节点 `ROOT` 绑定通道。
2. **五层物理节点独立绑定，不继承**：柜体、层、槽位、治具位、产品位均可直接绑定通道；父节点绑定的通道不会自动继承给子节点，节点间完全独立。
3. **未映射节点显式打标**：不强制整棵树所有节点都绑通道；未绑定通道的物理节点显式标记为 `NodeChannelMappingKind.Unmapped`，`ROOT` 标记为 `None`。
4. **单节点支持多通道，上限 256**：单个拓扑节点最多绑定 **256** 条通道（保留绑定顺序，同节点内禁止重复绑定同一通道）；项目总通道数不受 256 限制。
5. **允许跨节点共享同一通道**：多个不同拓扑节点可以共享同一个 `ChannelId`；提供双向 O(1) 查询，反向查询按拓扑树前序返回所有共享节点，并支持联动 `TopologyState` 过滤当前启用节点。
6. **装配即校验、共享通道只解析一次**：调用 `Bind<TChannel>` 时，每个唯一 `ChannelId` 只解析一次，共享该通道的多个节点拿到同一实例引用；若缺失实例或返回 `null`，装配时立刻报错（Fail-Fast）。
7. **构建后 100% 静态不可变**：`Build()` 生成独立快照，后续修改构建器不影响已生成映射；与动态启停状态 `TopologyState` 完全正交。停机维护时允许通过持久化层覆盖保存新配置，重新加载后内存仍为只读快照。

---

## 3. 核心层公开接口（`Anvil.Kernel.ChannelMapping`）

| 类型 | 职责 |
|---|---|
| `ChannelMappingRules` | 约束常量：`MaxChannelsPerNode = 256` |
| `ChannelId` | 不透明逻辑通道标识（自动去首尾空白、禁止空串、`Ordinal` 比较） |
| `NodeChannelMappingKind` / `NodeChannelMapping` | 单节点映射状态标记（`None` / `Unmapped` / `Mapped`）与通道列表 |
| `ChannelMapBuilder` | 静态映射构建器，所有校验原子执行，失败不留脏状态 |
| `ChannelMap` | 强绑定单棵 `TopologyTree` 的纯静态双向映射表，提供 `Bind<TChannel>` 装配入口 |
| `BoundChannel<TChannel>` / `BoundChannelMap<TChannel>` | 运行期已装配通道实例的纯只读无锁映射表 |

### 典型用法示意

```csharp
var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet, 1, 2);
var p1 = TopologyAddress.Create(cabinet: 1, product: 1);
var p2 = TopologyAddress.Create(cabinet: 1, product: 2);

var sharedBus = new ChannelId("ch-bus-01");
var p1Power = new ChannelId("ch-pwr-01");

// 1. 构建纯静态映射（不碰任何硬件对象）
var map = new ChannelMapBuilder(tree)
    .Bind(p1, [sharedBus, p1Power])
    .Bind(p2, sharedBus)
    .Build();

// 2. 启动程序按项目硬件配置，将真实通道实例一次性装配进来
var runtimeChannels = new Dictionary<ChannelId, IMyChannel>
{
    [sharedBus] = sharedHardwareChannel,
    [p1Power] = powerHardwareChannel,
};
var bound = map.Bind(runtimeChannels);

// 3. 运行期 O(1) 无锁查询
var p1Channels = bound.GetChannels(p1);
var affectedEnabledNodes = bound.GetEnabledNodes(sharedBus, topologyState);
```

---

## 4. 持久化适配层设计（`Anvil.Persistence`，SQLite + Dapper）

持久化层与 `Anvil.Hardware` 完全解耦：数据库只透传硬件类型标签 `kind` 与配置载荷 `config_json`，硬件参数解析由外层硬件适配层/启动程序完成。

### 4.1 SQLite 表结构

| 表名 | 主要字段 | 作用与约束 |
|---|---|---|
| `project_channels` | `(project_id, id)` (PK), `name`, `kind`, `config_json`, `sort_order` | 每项目独立一套物理通道配置；同项目 `name` 忽略大小写唯一；支持存在暂未绑定的备用通道；外键指向 `projects(id) ON DELETE CASCADE`。 |
| `project_channel_mappings` | `(project_id, address, channel_id)` (PK), `sort_order` | 存节点与通道的多对多顺序绑定；`CHECK (address <> 'ROOT')`、`CHECK (sort_order BETWEEN 0 AND 255)`、`UNIQUE (project_id, address, sort_order)` 物理保障单节点上限 256 与顺序；双复合外键指向同项目的 `project_topology_nodes` 与 `project_channels` 杜绝跨项目与悬空引用；建有 `(project_id, channel_id)` 反向索引。 |

### 4.2 仓储接口与读写规则

```csharp
public sealed record ProjectChannelDefinition(
    ChannelId Id, string Name, string Kind, string ConfigJson = "{}");

public sealed record NodeChannelBinding(
    TopologyAddress Address, IReadOnlyList<ChannelId> Channels);

public sealed record ProjectChannelMapping(
    string ProjectId,
    ImmutableArray<ProjectChannelDefinition> Channels,
    ChannelMap Map);

public interface IProjectChannelMappingStore
{
    Task<ProjectChannelMapping> SaveAsync(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<ProjectChannelDefinition> channels,
        IReadOnlyList<NodeChannelBinding> bindings,
        CancellationToken cancellationToken = default);

    Task<ProjectChannelMapping> LoadAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default);
}
```

- **停机覆盖保存（`SaveAsync`）**：先在内存完整校验并构建 `ChannelMap`，再在单个 `IMMEDIATE` 写事务内校验拓扑一致后先删旧再插新；任意失败完整回滚，不破坏旧配置。
- **快照一致读取（`LoadAsync`）**：在读事务中同时读取通道表与映射表，保证并发覆盖写入时不出现撕裂快照；未配置过通道的项目返回空通道列表与全 `Unmapped` 映射表；手改脏数据（空字段、断号 `sort_order`、越界坐标、悬空引用）一律抛 `InvalidDataException`。

---

## 5. 本期范围

- **本期已实现**：
  - `Anvil.Kernel.ChannelMapping` 纯静态映射模型、构建校验、双向查询、与 `TopologyState` 正交过滤，以及泛型运行期装配 `BoundChannelMap<TChannel>`；
  - `Anvil.Persistence`（SQLite + Dapper）的项目通道表、节点映射表、停机覆盖保存、快照一致读取与防脏数据重建校验。
- **后续演进（本期不提前铺摊子）**：
  - `Anvil.Application` 的交互式通道映射配置草稿器与 UI 对接说明；
  - `Anvil.Hardware` 的物理通道配置解析与运行期组装辅助。
