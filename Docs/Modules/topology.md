# 物理拓扑模块设计

| 项 | 内容 |
|---|---|
| 状态 | 核心层（第 2、3 节）与 SQLite + Dapper 持久化适配层（第 4 节）已实现；[前端（UI）对接说明](topology-ui.md) 已就绪 |
| 日期 | 2026-12-22 |
| 技术栈 | .NET 10 / C# 14 |
| 架构 | 六边形架构（核心层动静分离 + 独立持久化适配层） |

---

## 1. 模块定位与动静分离

这个模块用来把现实世界里的物理设备空间，在数字世界里映射成由“项目”统一管理的**物理拓扑树**（最多六层：`项目 → 柜体 → 层 → 槽位 → 治具位 → 产品位`）。

整个模块严格按**“静态拓扑资源”**与**“动态单节点启停状态”**拆成两层职责，不混在一起：

1. **静态拓扑资源（`TopologyTree` / `TopologyNode` / `TopologyAddress`）**：
   - 项目创建时生成一次，代表物理世界定型后的空间结构；**生成后 100% 纯只读不可变**（不带任何启停开关、不带锁、不带事件）。
2. **动态启停状态（`TopologyState`）**：
   - 独立挂在某棵静态 `TopologyTree` 之上，专门管理运行期任意物理节点（柜、层、槽、治具、产品位）的随时禁用与启用、父子级联计算与变更通知。
   - 某个节点一旦被禁用，重启软件后依然保持禁用，**只有手动打开禁用才会恢复启用**。
3. **持久化适配层（`Anvil.Persistence`，基于 `SQLite + Dapper`）**：
   - 与硬件层（`Anvil.Hardware`）和 UI 层互不依赖；
   - 静态项目拓扑写进显式节点表（创建项目写一次，之后只读）；单节点禁用写进独立的动态表（单行增删，绝不修改静态拓扑表）。

```mermaid
flowchart LR
    UI["UI 层 (只引 Anvil.Kernel)<br/>展示静态树 / 切换单节点启停"]
    Biz["其他业务模块<br/>按坐标查结构与当前可用工位"]

    subgraph Kernel["核心层 Anvil.Kernel.Topology (零外部依赖)"]
        Tree["静态拓扑资源<br/>(TopologyTree / TopologyNode / TopologyAddress)"]
        State["动态启停状态<br/>(TopologyState)"]
        State -->|只读参照| Tree
    end

    subgraph Persist["持久化适配层 Anvil.Persistence (SQLite + Dapper)"]
        ProjStore["静态拓扑仓储<br/>(SqliteProjectTopologyStore)"]
        StateStore["动态禁用仓储<br/>(SqliteTopologyStateStore)"]
    end

    UI -->|读静态结构| Tree
    UI -->|查状态 / 听事件| State
    Biz -->|查可用节点| State
    ProjStore -->|创建写入 / 读取还原| Tree
    StateStore -->|加载记忆 / 持久化切换| State
```

### 为什么拓扑寻址用 `TopologyAddress` 而不是 `UUID v7`

- **查找更快、不占额外字典内存**：`TopologyAddress` 自带每层物理序号（如 `C1.L2.P5`），在树里定位节点就是直接按序号取数组下标（1~5 步直达，四层全禁时 1 步直达），不用额外建一张大字典算哈希查表。
- **不用查树就能算关系**：只看两个 `TopologyAddress` 就能直接算出父节点、判断归属、按物理前序排队；`UUID v7` 只是一串时间戳加随机数，看不出空间层级关系。
- **位置天生稳定**：同一个物理工位无论什么时候加载，坐标永远是 `C1.L2.P5`。项目自身的 `Id`（或未来的测试流水记录）可以用 `UUID v7`，物理位置寻址用 `TopologyAddress`，各管各的。

---

## 2. 六层结构与启停规则

### 2.1 六层定义

| 层级 | 枚举值 | 性质 | 创建项目时能否整层裁掉 | 运行期能否单节点禁用 | 子节点数量 | 物理序号 |
|---|---|---|---|---|---|---|
| 0（根） | `Project`（项目） | 逻辑管理根 | 不能（必选根） | 不能（恒启用） | 0 ~ 128 | 0（根无序号） |
| 1 | `Cabinet`（柜体） | 物理位置 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 2 | `Layer`（层） | 物理位置 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 3 | `Slot`（槽位） | 物理位置 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 4 | `Fixture`（治具位） | 物理位置 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 5（叶） | `Product`（产品位） | 物理位置 | 不能（必选叶） | 可以 | 恒为 0 | 1 ~ 128 连续 |

### 2.2 构建期：中间四层裁剪（项目创建后锁定）

创建项目拓扑时通过 `TopologyMiddleLevels` 选择启用哪些中间层（共 16 种组合）。被禁用的中间层直接从树里省掉，下一层直接挂到上一层下面；四层全部禁用时，产品位直接挂在项目根下：

| 项目启用的中间层 | 实际挂载链路 | 产品位坐标示例 | 父坐标推导示例 |
|---|---|---|---|
| `All`（四层全开） | `项目 → 柜 → 层 → 槽 → 治具 → 产品` | `C1.L2.S3.F1.P12` | `C1.L2.S3.F1.P12` → `C1.L2.S3.F1` |
| `Cabinet \| Layer`（禁槽、治具） | `项目 → 柜 → 层 → 产品` | `C1.L2.P12` | `C1.L2.P12` → `C1.L2` → `C1` → `ROOT` |
| `Fixture`（只开治具） | `项目 → 治具 → 产品` | `F2.P8` | `F2.P8` → `F2` → `ROOT` |
| `None`（四层全禁用） | **`项目 → 产品`（直挂项目）** | **`P12`** | **`P12` → `ROOT`** |

### 2.3 运行期：单节点动态启用 / 禁用（`TopologyState`）

项目静态拓扑生成后不再变化；运行期的节点启停统一归 `TopologyState` 管理：

- **自身开关 `IsSelfEnabled(address)`**：该节点自己有没有被单独点禁用（`Project` 根恒为 `true`）。
- **实际有效状态 `IsEnabled(address)`**：只有**自己没被禁用，且头顶每一级祖先节点都没被禁用**时才为 `true`。

四条底线：
1. **静态资源零污染**：改单节点启停只改 `TopologyState` 和动态禁用表，绝不改动 `TopologyTree` 和静态节点表。
2. **禁用不改挂载和坐标**：把 `C1.L2` 禁用只是停用该层及其下属产品位，绝不把下属节点往上提拔合并。
3. **恢复父节点绝不误开单独禁用的子节点**：比如先单独禁用了坏工位 `C1.L1.P3`，后来整柜禁用 `C1`；等重新启用 `C1` 时，正常工位自动恢复，而 `P3` 继续保持禁用，**除非手动对 `P3` 打开启用**。
4. **重启持久记忆**：所有 `IsSelfEnabled == false` 的坐标实时落盘到 SQLite，软件重启加载后原样恢复禁用状态。

---

## 3. 核心层公开接口（`Anvil.Kernel.Topology`）

### 3.1 静态拓扑资源：`TopologyAddress` / `TopologyNode` / `TopologyTree` / `TopologyBuilder`

```csharp
[Flags]
public enum TopologyMiddleLevels : byte
{
    None = 0,
    Cabinet = 1 << 0,
    Layer = 1 << 1,
    Slot = 1 << 2,
    Fixture = 1 << 3,
    All = Cabinet | Layer | Slot | Fixture,
}

public readonly record struct TopologyAddress : IComparable<TopologyAddress>, ISpanParsable<TopologyAddress>
{
    public static TopologyAddress Root => default;
    public TopologyLevel Level { get; }
    public bool IsRoot { get; }
    public byte Index { get; }
    public TopologyAddress? Parent { get; }

    public static TopologyAddress Create(
        byte cabinet = 0, byte layer = 0, byte slot = 0, byte fixture = 0, byte product = 0);
    public static TopologyAddress ForProduct(byte product); // 四层全禁直挂项目：P1..P128
    public static TopologyAddress ForProduct(byte cabinet, byte layer, byte slot, byte fixture, byte product);

    public TopologyAddress Child(TopologyLevel childLevel, byte index);
    public bool MatchesLevels(TopologyMiddleLevels middleLevels);
    public bool IsAncestorOf(TopologyAddress other);
}

public sealed class TopologyNode
{
    public TopologyAddress Address { get; }
    public TopologyLevel Level { get; }
    public byte Index { get; }
    public TopologyNode? Parent { get; }
    public ImmutableArray<TopologyNode> Children { get; }
}

public sealed class TopologyTree
{
    public TopologyNode Root { get; }
    public TopologyMiddleLevels MiddleLevels { get; }
    public ImmutableArray<TopologyLevel> ActiveLevels { get; }
    public int TotalNodeCount { get; }

    public bool IsLevelEnabled(TopologyLevel level);
    public int GetNodeCount(TopologyLevel level);
    public bool Contains(TopologyAddress address);
    public bool TryGetNode(TopologyAddress address, out TopologyNode? node);
    public TopologyNode GetNode(TopologyAddress address);

    public IEnumerable<TopologyNode> GetAllNodes();
    public IEnumerable<TopologyNode> GetNodes(TopologyLevel level);
    public IEnumerable<TopologyNode> GetDescendants(TopologyAddress rootAddress, TopologyLevel? targetLevel = null);
    public IEnumerable<TopologyNode> GetAncestors(TopologyAddress address);

    public static TopologyTree CreateUniform(
        TopologyMiddleLevels middleLevels, params ReadOnlySpan<int> countsPerChildLevel);
}

public sealed class TopologyBuilder
{
    public TopologyBuilder(TopologyMiddleLevels middleLevels = TopologyMiddleLevels.All);
    public TopologyMiddleLevels MiddleLevels { get; }
    public TopologyNodeBuilder Root { get; }

    public TopologyNodeBuilder AddChild();
    public TopologyBuilder AddChildren(int count, Action<TopologyNodeBuilder>? configure = null);
    public TopologyTree Build();
}
```

### 3.2 动态单节点启停状态：`TopologyState`

```csharp
public readonly record struct TopologyStateChangedEventArgs(
    TopologyNode TargetNode,
    bool IsSelfEnabled,
    bool IsEnabled,
    ImmutableArray<TopologyNode> EffectiveChangedNodes);

public sealed class TopologyState
{
    public TopologyState(
        TopologyTree tree,
        IEnumerable<TopologyAddress>? initialDisabled = null,
        ILogger? logger = null);

    public TopologyTree Tree { get; }
    public int EnabledNodeCount { get; }
    public int SelfDisabledCount { get; }

    public bool IsSelfEnabled(TopologyAddress address);
    public bool IsEnabled(TopologyAddress address);
    public int GetEnabledNodeCount(TopologyLevel level);

    public bool SetEnabled(TopologyAddress address, bool enabled);
    public ImmutableArray<TopologyAddress> GetSelfDisabledAddresses();

    public IEnumerable<TopologyNode> GetEnabledNodes(TopologyLevel level);
    public IEnumerable<TopologyNode> GetEnabledDescendants(
        TopologyAddress rootAddress, TopologyLevel? targetLevel = null);

    public event Action<TopologyState, TopologyStateChangedEventArgs>? StateChanged;
}
```

---

## 4. 持久化适配层设计（`Anvil.Persistence`，SQLite + Dapper）

### 4.1 SQLite 表结构（显式节点表 + 动静物理分表）

每次打开连接自动开启 `PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;`，初始化库时开启 `WAL` 模式：

| 表名 | 性质 | 主要字段 | 作用与约束 |
|---|---|---|---|
| `projects` | **静态表** | `id` (PK), `name`, `middle_levels` | 仅存项目 `Id`、`Name` 与创建时锁定的中间层掩码（`0..15`）。 |
| `project_topology_nodes` | **静态表（显式节点）** | `(project_id, address)` (PK), `parent_address`, `level`, `local_index` | 树上每个节点存 1 行（含 `'ROOT'` 与全部物理节点）；自引用外键 + 项目外键 `ON DELETE CASCADE`；创建项目时单事务原子写入，之后永远只读，方便外部工具直观查看和其他业务表做外键关联。 |
| `project_disabled_nodes` | **动态状态表** | `(project_id, address)` (PK) | **只存当前自身被禁用的物理节点坐标**；复合外键指向 `project_topology_nodes(project_id, address) ON DELETE CASCADE` 且禁止写入 `'ROOT'`；点禁用插入一行，**只有手动恢复启用才删除该行**。 |

### 4.2 仓储接口与脏活兜底

```csharp
public sealed record ProjectSummary(string Id, string Name);
public sealed record ProjectTopology(string Id, string Name, TopologyTree Tree);

// 1. 静态项目拓扑仓储（只提供创建、查询、列表与删除，不提供修改拓扑结构接口）
public interface IProjectTopologyStore
{
    Task CreateAsync(string id, string name, TopologyTree tree, CancellationToken cancellationToken = default);
    Task<ProjectTopology?> TryGetAsync(string id, CancellationToken cancellationToken = default);
    Task<ProjectTopology> GetAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default);
}

// 2. 动态单节点禁用仓储（持久化启停变更并与内存 TopologyState 串行同步）
public interface ITopologyStateStore
{
    Task<TopologyState> LoadStateAsync(
        string projectId, TopologyTree tree, CancellationToken cancellationToken = default);

    Task<bool> SetNodeEnabledAsync(
        string projectId, TopologyState state, TopologyAddress address, bool enabled,
        CancellationToken cancellationToken = default);
}
```

适配层内部已收口的脏活：
- **Dapper 坐标转换**：内置 `TopologyAddressTypeHandler`，参数与字段自动按规范坐标字符串（如 `"C1.L2.P5"`）读写。
- **防手改数据库脏数据**：`GetAsync` 从 `project_topology_nodes` 读出所有行后，重新通过 `TopologyBuilder` 严格校验 `ROOT` 唯一性、层级掩码匹配、`1..N` 连续不跳号、不超 128 及无孤儿断链行；`LoadStateAsync` 校验所有禁用坐标必须属于该树物理节点。一旦 `.db` 文件被外部工具改坏，当场抛出 `InvalidDataException` 拦截。
- **落盘与内存并发一致**：`SqliteTopologyStateStore.SetNodeEnabledAsync` 内部用异步门闩把 SQLite 增删和内存 `state.SetEnabled` 串行绑定，多线程同时切换工位时数据库与内存绝不偏离。

### 4.3 典型使用流程

```csharp
var db = new SqliteTopologyDatabase("Data Source=anvil.db");
await db.InitializeAsync(ct);

var projectStore = new SqliteProjectTopologyStore(db);
var stateStore = new SqliteTopologyStateStore(db);

// 1. 新建项目：静态拓扑一次性入库（写完锁定）
var projectId = Guid.CreateVersion7().ToString();
var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer, 2, 4, 16);
await projectStore.CreateAsync(projectId, "高温老化项目A", tree, ct);

// 2. 打开项目：分别加载静态拓扑树与上次记住的动态启停状态
var project = await projectStore.GetAsync(projectId, ct);
var state = await stateStore.LoadStateAsync(project.Id, project.Tree, ct);

// 3. 运行中随时禁用坏工位（写入 project_disabled_nodes，重启依然记住，直到手动设为 true 才恢复）
await stateStore.SetNodeEnabledAsync(project.Id, state, TopologyAddress.Parse("C1.L2.P5"), enabled: false, ct);
```

---

## 5. 本期范围

- **本期已实现**：
  - 核心层纯静态六层物理拓扑树（支持构建期中间四层自由裁剪、四层全禁直挂项目、`1..128` 连续不跳号与紧凑寻址坐标 `TopologyAddress`）；
  - 核心层独立动态启停状态 `TopologyState`（全五层物理节点随时启停、父子级联、恢复父节点不误开单独禁用子节点、无锁读取与变更事件）；
  - `Anvil.Persistence`（`SQLite + Dapper`）持久化适配层（`Id + Name` 项目主表、显式静态节点表、独立动态禁用记忆表、防篡改重建校验与并发同步）。
- **本期不触碰**：
  - 硬件通道绑定与具体硬件通信（与 `Anvil.Hardware` 完全解耦）；
  - 项目静态拓扑创建后的结构改写（物理结构不变）。
