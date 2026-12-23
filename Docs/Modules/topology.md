# 物理拓扑与控制组模块设计

| 项 | 内容 |
|---|---|
| 状态 | 核心层（第 2、3 节）与 SQLite + Dapper 持久化适配层（第 4 节）已实现；[前端（UI）对接说明](topology-ui.md) 已就绪 |
| 日期 | 2026-12-22 |
| 技术栈 | .NET 10 / C# 14 |
| 架构 | 六边形架构（核心层动静分离 + 独立持久化适配层） |

---

## 1. 模块定位与动静分离

这个模块用来把现实世界里的物理设备空间，在数字世界里生成由“项目”统一管理的**物理拓扑树**（最多六层：`项目 → 柜体 → 层 → 槽位 → 治具位 → 产品位`），并支持把树上分散的物理节点打包成共同控制的**控制组**。

整个模块严格按**“两层静态资源 + 一层动态状态”**拆分，职责清晰、互不串味：

1. **静态拓扑资源（`TopologyTree` / `TopologyNode` / `TopologyAddress`）**：
   - 项目创建时第一步生成，定死物理空间结构与寻址坐标；**生成后 100% 纯只读不可变**。
2. **静态控制组资源（`ControlGroupSet` / `ControlGroup` / `NodeAllocation`）**：
   - 在项目拓扑结构建好之后第二步创建，把树上的物理节点打包进各自的控制组；**分配完成后同样作为静态资源 100% 只读锁定，运行期不发生变动**。
   - 未进任何控制组的物理节点，统一显式打上 **`Unassigned`（未分配）** 标记。
3. **动态单节点启停状态（`TopologyState`）**：
   - 运行期唯一可随时变化的状态，管理任意五层物理节点的禁用与恢复。
   - **禁用只是节点运行状态，绝不改变静态拓扑结构和控制组资源分配**；节点一旦禁用，重启后依然记住，**只有手动打开禁用才会恢复启用**。
4. **持久化适配层（`Anvil.Persistence`，`SQLite + Dapper`）**：
   - 与硬件层（`Anvil.Hardware`）和 UI 层互不依赖；静态资源按显式节点行写入（写一次只读），动态禁用单独存表。

```mermaid
flowchart TB
    subgraph StaticLayer["静态资源层（生成后 100% 只读不可变、无锁）"]
        Tree["1. 物理拓扑树 (TopologyTree)<br/>定义物理节点与父子结构"]
        Groups["2. 控制组集合 (ControlGroupSet)<br/>建树后创建，绑定唯一 TopologyTree（不跨项目）<br/>固化组归属与 Unassigned 未分配标记"]
        Groups -->|强绑定同一棵树| Tree
    end

    subgraph DynamicLayer["动态运行状态层（运行期随时切换并持久记忆）"]
        State["3. 单节点启停状态 (TopologyState)<br/>只管节点当前是否禁用，不影响控制组分配"]
        State -->|只读参照| Tree
    end

    Persist["持久化适配层 Anvil.Persistence (SQLite + Dapper)<br/>静态表写一次只读 | 动态禁用表独立增删"]
    Persist -->|存取| Tree & Groups & State
```

### 为什么拓扑寻址用 `TopologyAddress` 而不是 `UUID v7`

- **查找更快、零额外字典**：`TopologyAddress` 自带每层物理序号（如 `C1.L2.P5`），在树里定位节点就是直接按序号取数组下标（1~5 步直达，四层全禁时 1 步直达），不用额外建全局字典算哈希查表。
- **不用查树就能算关系**：只看两个 `TopologyAddress` 就能直接算出父节点、判断祖先归属（控制组防重叠全靠它）、按物理前序排队。
- **位置天生稳定**：同一工位无论何时加载，坐标恒定不变。项目自身的 `Id`、控制组 `Id` 或未来的测试记录可以用 `UUID v7`，物理位置寻址用 `TopologyAddress`。

---

## 2. 核心规则与底线

### 2.1 六层拓扑与中间层裁剪

| 层级 | 枚举值 | 性质 | 建树时能否整层裁掉 | 能否分配进控制组 | 运行期能否单节点禁用 | 子节点数量 | 物理序号 |
|---|---|---|---|---|---|---|---|
| 0（根） | `Project`（项目） | 逻辑管理根 | 不能（必选根） | 不能 | 不能（恒启用） | 0 ~ 128 | 0 |
| 1 | `Cabinet`（柜体） | 物理位置 | 可以 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 2 | `Layer`（层） | 物理位置 | 可以 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 3 | `Slot`（槽位） | 物理位置 | 可以 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 4 | `Fixture`（治具位） | 物理位置 | 可以 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 5（叶） | `Product`（产品位） | 物理位置 | 不能（必选叶） | 可以 | 可以 | 恒为 0 | 1 ~ 128 连续 |

创建拓扑时通过 `TopologyMiddleLevels` 决定启用哪几个中间层（共 16 种组合）。被裁掉的中间层直接省略；当四层全部禁用（`None`）时，产品位直接挂在项目根下（坐标 `P1 .. P128`）。

### 2.2 控制组（`ControlGroup`）的 6 条硬规则

1. **先建拓扑、再建控制组**：必须先有项目的静态 `TopologyTree`，才能在这棵树上创建并固化 `ControlGroupSet`；控制组强绑定单棵树，**绝不能跨项目**。
2. **至少一组、组内非空且同项目禁止重名**：提交保存锁定控制组时，该项目**至少必须有 1 个控制组**，每个控制组**至少必须包含 1 个物理节点**（禁止 0 节点空组和项目根 `ROOT`），且同一项目内**禁止控制组重名**（忽略大小写与首尾空白）。
3. **父进组、子自动随父进组（方案 A）**：把父节点（如整层 `C1.L1`）分配给某个控制组后，`C1.L1` 标为 `AssignedRoot`（直接分配），它下面的全部子孙节点自动标为 `AssignedInherited`（继承归属）一并进入该组；同组内若同时存在父节点和子节点，自动合并为顶层父节点。
4. **单节点绝不进多组（跨组双向互斥）**：同一个项目内，不同控制组之间严禁任何重叠——**直接抢同一节点**、**父锁子**（A 组占了 `C1.L1`，B 组再选 `C1.L1.P2`）、**子反锁父**（A 组占了 `C1.L1.P2`，B 组再整包选 `C1.L1`）全部当场拦截。
5. **未分配节点显式打标**：不强制树上所有节点都进组；凡是没有进入任何控制组的物理节点，全部显式打上 **`NodeAllocationKind.Unassigned`（未分配）** 标记。
6. **生成后静态锁定、与禁用状态正交**：在可视化草稿页（`ControlGroupAllocationDraft`）编辑确认后一次性落库固化，生成后不再变动；运行期禁用某个节点不影响它的控制组归属，调用 `group.GetEnabledNodes(state)` 即可取到该组内当前有效启用的节点。

### 2.3 单节点动态启用 / 禁用（`TopologyState`）

- `IsSelfEnabled(address)`：节点自身的独立开关；
- `IsEnabled(address)`：实际有效状态（自身启用且所有祖先节点均启用时为 `true`）。
- **安全恢复不误开故障工位**：先单独禁用坏插座 `C1.L1.P3`，再整柜禁用 `C1`；等重新启用 `C1` 时，正常工位恢复，而 `P3` 继续保持禁用，**除非手动对 `P3` 打开启用**。

---

## 3. 核心层公开接口（`Anvil.Kernel.Topology`）

### 3.1 静态拓扑树：`TopologyAddress` / `TopologyNode` / `TopologyTree` / `TopologyBuilder`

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
```

### 3.2 静态控制组与分配标记：`NodeAllocation` / `ControlGroup` / `ControlGroupSet`

```csharp
public enum NodeAllocationKind : byte
{
    None = 0,              // 项目根节点 ROOT
    Unassigned = 1,        // 未分配的物理节点（显式打标）
    AssignedRoot = 2,      // 显式分配进组的顶层物理节点
    AssignedInherited = 3, // 随上级父节点自动继承进组的子节点
}

public readonly record struct NodeAllocation(NodeAllocationKind Kind, ControlGroup? Group)
{
    public bool IsAssigned => Group is not null;
    public bool IsUnassigned => Kind == NodeAllocationKind.Unassigned;
}

public sealed class ControlGroup
{
    public string Id { get; }
    public TopologyTree Tree { get; }
    public ImmutableArray<TopologyAddress> AssignedRoots { get; }
    public int TotalNodeCount { get; }

    public int GetNodeCount(TopologyLevel level);
    public bool Contains(TopologyAddress address);
    public IEnumerable<TopologyNode> GetAllNodes();
    public IEnumerable<TopologyNode> GetNodes(TopologyLevel level);
    public IEnumerable<TopologyNode> GetEnabledNodes(TopologyState state, TopologyLevel? targetLevel = null);
}

public sealed class ControlGroupSet
{
    public TopologyTree Tree { get; }
    public ImmutableArray<ControlGroup> Groups { get; }
    public int AssignedNodeCount { get; }
    public int UnassignedNodeCount { get; }

    public bool TryGetGroup(string groupId, out ControlGroup? group);
    public ControlGroup GetGroup(string groupId);

    public NodeAllocation GetAllocation(TopologyAddress address);
    public bool TryGetOwningGroup(TopologyAddress address, out ControlGroup? group);
    public bool IsAssigned(TopologyAddress address);
    public bool IsUnassigned(TopologyAddress address);

    public IEnumerable<TopologyNode> GetUnassignedNodes(TopologyLevel? level = null);
}

public sealed class ControlGroupSetBuilder
{
    public ControlGroupSetBuilder(TopologyTree tree);
    public ControlGroupSetBuilder AddGroup(string groupId, IEnumerable<TopologyAddress> assignedNodes);
    public ControlGroupSet Build();
}
```

### 3.3 动态单节点启停：`TopologyState`

```csharp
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
    public bool SetEnabled(TopologyAddress address, bool enabled);
    public ImmutableArray<TopologyAddress> GetSelfDisabledAddresses();
    public IEnumerable<TopologyNode> GetEnabledNodes(TopologyLevel level);

    public event Action<TopologyState, TopologyStateChangedEventArgs>? StateChanged;
}
```

---

## 4. 持久化适配层设计（`Anvil.Persistence`，SQLite + Dapper）

### 4.1 SQLite 表结构（全部采用显式节点行 + 动静物理分表）

| 表名 | 性质 | 主要字段 | 作用与约束 |
|---|---|---|---|
| `projects` | **静态表** | `id` (PK), `name`, `middle_levels`, `control_groups_created` | 存项目 `Id`、`Name`、中间层掩码及控制组是否已固化标志（`0/1`）。 |
| `project_topology_nodes` | **静态表（显式节点）** | `(project_id, address)` (PK), `parent_address`, `level`, `local_index` | 树上每个节点存 1 行；自引用外键 + 项目外键 `ON DELETE CASCADE`；创建项目拓扑时一次性写入。 |
| `project_control_groups` | **静态表** | `(project_id, id)` (PK), `name`, `sort_order` | 存项目下的控制组 `Id + Name` 及顺序，外键指向 `projects(id) ON DELETE CASCADE`。 |
| `project_node_allocations` | **静态表（显式归属）** | `(project_id, address)` (PK), `allocation_kind`, `group_id` | **树上每个物理节点存 1 行**，直观记录 `'AssignedRoot'`、`'AssignedInherited'` 或 **`'Unassigned'`**（未分配时 `group_id` 为 `NULL`）；双复合外键同时绑定同项目的节点表与控制组表，物理杜绝跨项目与多组冲突。 |
| `project_disabled_nodes` | **动态状态表** | `(project_id, address)` (PK) | **只存当前自身被禁用的物理节点坐标**；禁用插入一行，手动恢复启用才删除该行，与四张静态表彻底隔离。 |

### 4.2 三个仓储接口与标准创建顺序

```csharp
// 第 1 步：项目静态拓扑仓储
public interface IProjectTopologyStore
{
    Task CreateAsync(string id, string name, TopologyTree tree, CancellationToken cancellationToken = default);
    Task<ProjectTopology?> TryGetAsync(string id, CancellationToken cancellationToken = default);
    Task<ProjectTopology> GetAsync(string id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProjectListItem>> ListAsync(CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default);
}

// 第 2 步：项目静态控制组仓储（必须在项目拓扑创建完成后一次性写入固化）
public interface IProjectControlGroupStore
{
    Task<ProjectControlGroups> CreateAsync(
        string projectId, TopologyTree tree, IReadOnlyList<ControlGroupDefinition> groups,
        CancellationToken cancellationToken = default);
    Task<ProjectControlGroups?> TryGetAsync(
        string projectId, TopologyTree tree, CancellationToken cancellationToken = default);
    Task<ProjectControlGroups> GetAsync(
        string projectId, TopologyTree tree, CancellationToken cancellationToken = default);
}

// 第 3 步：运行期单节点禁用动态仓储
public interface ITopologyStateStore
{
    Task<TopologyState> LoadStateAsync(
        string projectId, TopologyTree tree, CancellationToken cancellationToken = default);
    Task<bool> SetNodeEnabledAsync(
        string projectId, TopologyState state, TopologyAddress address, bool enabled,
        CancellationToken cancellationToken = default);
}
```

### 4.3 典型使用流程

```csharp
var db = new SqliteTopologyDatabase("Data Source=anvil.db");
await db.InitializeAsync(ct);

var projectStore = new SqliteProjectTopologyStore(db);
var groupStore = new SqliteProjectControlGroupStore(db);
var stateStore = new SqliteTopologyStateStore(db);

// 1. 先创建项目静态拓扑结构
var projectId = Guid.CreateVersion7().ToString();
var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer, 2, 2, 8);
await projectStore.CreateAsync(projectId, "高温老化项目A", tree, ct);

// 2. 拓扑建好后，再创建并固化静态控制组（其余物理节点自动落库打上 Unassigned 标记）
var projectGroups = await groupStore.CreateAsync(
    projectId,
    tree,
    [
        new ControlGroupDefinition("g-1", "1号柜1层组", [TopologyAddress.Parse("C1.L1")]),
        new ControlGroupDefinition("g-2", "跨柜抽检组", [TopologyAddress.Parse("C1.L2.P1"), TopologyAddress.Parse("C2.L1.P1")]),
    ],
    ct);

// 3. 运行期加载动态启停状态，并取某个控制组当前有效启用的全部产品位
var state = await stateStore.LoadStateAsync(projectId, tree, ct);
var activeProductsInGroup1 = projectGroups.GroupSet
    .GetGroup("g-1")
    .GetEnabledNodes(state, TopologyLevel.Product);
```

---

## 5. 本期范围

- **本期已实现**：
  - 核心层纯静态六层物理拓扑树（`TopologyTree` / `TopologyAddress`，支持构建期中间四层裁剪与直挂项目）；
  - 核心层纯静态控制组与未分配打标（`ControlGroupSet` / `ControlGroup` / `NodeAllocation`，强制单组非空、父进组子继承、跨组双向互斥、不跨项目、未分配节点显式标记 `Unassigned`）；
  - 核心层独立动态启停状态（`TopologyState`，与静态拓扑和静态控制组完全正交）；
  - `Anvil.Persistence`（`SQLite + Dapper`）持久化适配层（显式拓扑节点表、显式全节点控制组归属表、独立动态禁用表、先后创建顺序校验与防手改脏数据重建校验）。
- **本期不触碰**：
  - 硬件通道绑定与通信协议；
  - 控制组之上的时间轴调度执行器（后续基于 `ControlGroup` + `TopologyState` 演进）。
