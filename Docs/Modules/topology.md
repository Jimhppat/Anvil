# 物理拓扑模块设计

| 项 | 内容 |
|---|---|
| 状态 | 已实现 |
| 日期 | 2026-12-22 |
| 技术栈 | .NET 10 / C# 14 |
| 架构 | 六边形架构（核心层纯结构模型） |

---

## 1. 模块定位与整体结构

这个模块用来把现实世界里的物理设备空间，在数字世界里生成一棵由“项目”统一管理的**物理拓扑树**（最多六层：`项目 → 柜体 → 层 → 槽位 → 治具位 → 产品位`）。

按六边形架构切分，核心层只管“**空间长什么样、每个位置在哪、哪个位置现在启用还是停用**”：

- **管什么**：
  - 六层拓扑规则与数量上限校验（每个父节点最多挂 `0 ~ 128` 个子节点，从 `1` 开始连续编号不跳号；产品位下面固定 `0` 个子节点）。
  - **生成拓扑时裁剪中间层**：不同设备结构深浅不同，生成拓扑时可以决定 `柜体、层、槽位、治具位` 这四层启用哪几层；四层全禁用时，产品位直接挂在项目下面。
  - **生成后锁定结构、运行期随时启停单节点**：项目拓扑一旦生成，物理层级和节点位置就固定不变了；运行过程中可以随时禁用或重新启用任意单个物理节点（柜、层、槽、治具、产品位），并自动级联到下属节点。
  - 每个节点的寻址坐标 `TopologyAddress`、按坐标快速定位、上下级查询与启用节点统计。
- **不管什么**：
  - 不管串口、网口、PLC、从站号（和 [硬件连接模块](connectivity.md) 互不依赖，由外层按坐标去绑定通道）。
  - 不管产品条码、测试步骤、温度曲线、报警或历史测试记录（业务模块自己拿坐标当 Key 存运行数据）。
  - 不管界面上的显示名称、别名备注、颜色和排版（UI 层拿坐标贴自己的名称标签）。

```mermaid
flowchart LR
    UI["UI 层 (贴显示名称 / 树形展示 / 点单节点启停)"]
    Biz["业务调度模块 (按坐标取启用产品位 / 存测试状态)"]

    subgraph Core["核心层 Anvil.Kernel.Topology (不碰硬件 / UI / 业务数据)"]
        Builder["拓扑构建器 (TopologyBuilder)"]
        Tree["项目拓扑树 (TopologyTree)"]
        Addr["寻址坐标 (TopologyAddress)"]
        Builder -->|构建并锁定结构| Tree
        Tree --- Addr
    end

    Map["硬件映射层 (把 TopologyAddress 绑到 通道 + 从站号)"]
    Host["启动 / 项目加载程序 (读项目配置 / 生成拓扑树)"]

    Host -.->|生成拓扑| Builder
    UI -->|查结构 / 切启停 / 听事件| Tree
    Biz -->|查启用工位 / 听事件| Tree
    Map -->|按坐标定位物理位| Addr
```

### 为什么寻址用 `TopologyAddress` 而不是 `UUID v7`

- **查找更快、不占额外字典内存**：`TopologyAddress` 本身就带着每一层的物理序号（比如 `C1.L2.P5`），在树里找节点就是按序号直接取数组下标（1~5 步直达，四层全禁用时 1 步直达）；如果用 `UUID v7`，它只是一串时间戳加随机数，看不出在哪个柜哪一层，必须额外建一张全局大字典算哈希查表，体积翻倍、查找更慢。
- **不用查树就能算关系**：只看两个 `TopologyAddress`，就能直接算出谁是谁的父节点、属不属于同一个柜体、按物理顺序怎么排队；`UUID v7` 做不到。
- **位置天生稳定**：同一个物理工位无论什么时候加载项目，坐标永远是 `C1.L2.P5`，外部绑定的硬件通道和界面配置天然对齐。`UUID v7` 留给以后需要存数据库的“某次测试任务流水号”或“某颗被测品的历史记录 ID”，物理位置用坐标、历史流水用 `UUID v7`，各管各的。

---

## 2. 结构规则与状态流转

### 2.1 六层定义

| 层级 | 枚举值 | 性质 | 生成时能否整层裁掉 | 运行期能否单节点禁用 | 子节点数量 | 物理序号 |
|---|---|---|---|---|---|---|
| 0（根） | `Project`（项目） | 逻辑管理根 | 不能（必选根） | 不能（恒启用） | 0 ~ 128 | 0（根无序号） |
| 1 | `Cabinet`（柜体） | 物理位置 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 2 | `Layer`（层） | 物理位置 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 3 | `Slot`（槽位） | 物理位置 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 4 | `Fixture`（治具位） | 物理位置 | 可以 | 可以 | 0 ~ 128 | 1 ~ 128 连续 |
| 5（叶） | `Product`（产品位） | 物理位置 | 不能（必选叶） | 可以 | 恒为 0 | 1 ~ 128 连续 |

### 2.2 构建期：决定中间四层留哪几层（生成后结构锁定）

不同项目的硬件形态差别很大：大型老化房五层物理结构全有，小型桌面工装可能连机柜和治具都没有，项目下面直接就是一排产品位。

因此，在**创建拓扑结构时**通过 `TopologyMiddleLevels` 选定本项目启用哪几个中间层（共 16 种组合）。被禁用的中间层直接从树里省掉，下一层直接挂到上一层下面：

```mermaid
flowchart LR
    subgraph Full["四层全开 (All)"]
        R1["Project (ROOT)"] --> C1["Cabinet (C1)"] --> L1["Layer (...L1)"] --> S1["Slot (...S1)"] --> F1["Fixture (...F1)"] --> P1["Product (...P1~P128)"]
    end

    subgraph Partial["只开柜体 + 层 (Cabinet | Layer)"]
        R2["Project (ROOT)"] --> C2["Cabinet (C1)"] --> L2["Layer (C1.L1)"] --> P2["Product (C1.L1.P1~P128)"]
    end

    subgraph Direct["四层全禁用 (None，直挂项目)"]
        R3["Project (ROOT)"] --> P3["Product (P1~P128)"]
    end
```

对应的寻址坐标会自动省略被裁掉的层级，保持干净统一：

| 项目启用的中间层 | 实际挂载链路 | 产品位坐标示例 | 父坐标推导示例 |
|---|---|---|---|
| `All`（四层全开） | `项目 → 柜 → 层 → 槽 → 治具 → 产品` | `C1.L2.S3.F1.P12` | `C1.L2.S3.F1.P12` → `C1.L2.S3.F1` |
| `Cabinet \| Layer`（禁槽、治具） | `项目 → 柜 → 层 → 产品` | `C1.L2.P12` | `C1.L2.P12` → `C1.L2` → `C1` → `ROOT` |
| `Fixture`（只开治具） | `项目 → 治具 → 产品` | `F2.P8` | `F2.P8` → `F2` → `ROOT` |
| `None`（四层全禁用） | **`项目 → 产品`（直挂项目）** | **`P12`** | **`P12` → `ROOT`** |

### 2.3 运行期：随时启用 / 禁用单个物理节点

当项目把 `TopologyTree` 创建出来之后，证明物理世界里的机柜和工位排布已经定型——**不能再增删节点，也不能再禁用或启用整个层级**。运行期唯一会变的是**某个具体物理节点当前能不能用**（比如 2 号槽位断电检修、或者 3 号产品插座针歪了要屏蔽）。

每个节点身上有两个布尔状态，职责分明：

| 属性 | 含义 |
|---|---|
| `IsSelfEnabled` | **自身开关**：这个节点自己有没有被单独点禁用（`Project` 根恒为 `true`）。 |
| `IsEnabled` | **实际有效状态**：这个节点现在到底能不能用——只有**自己没被禁用，而且头顶上每一级父节点都没被禁用**时才为 `true`。 |

### 四条底线

1. **生成后物理结构绝不动**：`TopologyTree` 一旦建好，层级、节点数、父子关系和每个节点的 `TopologyAddress` 永远不变。
2. **单节点禁用只停用、绝不改坐标和挂载位置**：运行期把 `C1.L2` 禁用，是为了让第 2 层下面的产品位暂停参与业务，不会把第 2 层的子节点往上提拔挂到 `C1` 下面（否则会导致编号重排、撞破 128 上限、硬件通道发错工位）。
3. **父节点恢复启用时，绝不误开之前单独屏蔽的坏工位**：比如先单独禁用了坏插座 `C1.L1.P3`（`P3.IsSelfEnabled = false`），后来整柜停用 `C1`，等修好重新启用 `C1` 时，`C1` 下正常产品位自动恢复 `IsEnabled = true`，而 `P3` 因为自身开关仍是 `false`，继续保持禁用，绝不会误通电。
4. **多线程并发读写安全**：业务线程随时无锁读 `IsEnabled` 和遍历启用工位；界面或运维线程随时调 `SetNodeEnabled` 改状态；事件通知在内部锁外触发，回调里查树或联动操作不会死锁。

---

## 3. 核心层公开接口（`Anvil.Kernel.Topology`）

整个模块不拆冗余的 `CabinetNode`、`LayerNode` 子类，收口为以下几个核心类型：

### 3.1 层级枚举与中间层掩码

```csharp
public enum TopologyLevel : byte
{
    Project = 0,
    Cabinet = 1,
    Layer = 2,
    Slot = 3,
    Fixture = 4,
    Product = 5,
}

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
```

`TopologyMiddleLevels` 只暴露中间四个可选物理层，从类型上直接杜绝误把 `Project` 或 `Product` 整层禁掉。

### 3.2 寻址坐标：`TopologyAddress`

不可变值类型，可直接用作 `Dictionary` 的 Key、支持按树的前序顺序比较大小、支持字符串解析与格式化（如 `"ROOT"`、`"P12"`、`"C1.L2.P5"`）：

```csharp
public readonly record struct TopologyAddress : IComparable<TopologyAddress>, ISpanParsable<TopologyAddress>
{
    public static TopologyAddress Root => default;

    public TopologyLevel Level { get; }
    public bool IsRoot { get; }
    public byte Index { get; }              // 当前层级物理序号 (1~128)，根节点为 0
    public TopologyAddress? Parent { get; } // 自动跳过被禁用的中间层

    public byte Cabinet { get; }
    public byte Layer { get; }
    public byte Slot { get; }
    public byte Fixture { get; }
    public byte Product { get; }

    // 自由组合创建（省掉的层级保持默认 0，存在的层级填 1~128）
    public static TopologyAddress Create(
        byte cabinet = 0, byte layer = 0, byte slot = 0, byte fixture = 0, byte product = 0);

    // 常用快捷创建
    public static TopologyAddress ForCabinet(byte cabinet);
    public static TopologyAddress ForLayer(byte cabinet, byte layer);
    public static TopologyAddress ForSlot(byte cabinet, byte layer, byte slot);
    public static TopologyAddress ForFixture(byte cabinet, byte layer, byte slot, byte fixture);
    public static TopologyAddress ForProduct(byte product); // 四层全禁用时直挂项目：P1..P128
    public static TopologyAddress ForProduct(byte cabinet, byte layer, byte slot, byte fixture, byte product);

    public TopologyAddress Child(TopologyLevel childLevel, byte index);
    public bool HasLevel(TopologyLevel level);
    public bool MatchesLevels(TopologyMiddleLevels middleLevels);
    public bool TryGetAncestor(TopologyLevel level, out TopologyAddress ancestor);
    public bool IsAncestorOf(TopologyAddress other);
    public bool IsDescendantOf(TopologyAddress other);

    public static TopologyAddress Parse(ReadOnlySpan<char> s, IFormatProvider? provider = null);
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out TopologyAddress result);
}
```

### 3.3 树节点与项目拓扑树：`TopologyNode` / `TopologyTree`

```csharp
public sealed class TopologyNode
{
    public TopologyAddress Address { get; }
    public TopologyLevel Level { get; }
    public byte Index { get; }
    public bool IsRoot { get; }
    public bool IsLeaf { get; }

    public bool IsSelfEnabled { get; }
    public bool IsEnabled { get; }

    public TopologyNode? Parent { get; }
    public ImmutableArray<TopologyNode> Children { get; } // 按 1..N 顺序排列，产品位为空
    public int ChildCount { get; }

    public bool TryGetChild(byte index, out TopologyNode? child);
    public TopologyNode GetChild(byte index);
    public IEnumerable<TopologyNode> GetAncestors();
    public IEnumerable<TopologyNode> GetDescendants(TopologyLevel? targetLevel = null, bool enabledOnly = false);
}

public readonly record struct TopologyNodeEnabledChangedEventArgs(
    TopologyNode TargetNode,
    bool IsSelfEnabled,
    bool IsEnabled,
    ImmutableArray<TopologyNode> EffectiveChangedNodes);

public sealed class TopologyTree
{
    public TopologyNode Root { get; }
    public TopologyMiddleLevels MiddleLevels { get; }
    public ImmutableArray<TopologyLevel> ActiveLevels { get; }

    public int TotalNodeCount { get; }
    public int EnabledNodeCount { get; }

    public bool IsLevelEnabled(TopologyLevel level);
    public int GetNodeCount(TopologyLevel level);
    public int GetEnabledNodeCount(TopologyLevel level);

    public bool Contains(TopologyAddress address);
    public bool TryGetNode(TopologyAddress address, out TopologyNode? node);
    public TopologyNode GetNode(TopologyAddress address);

    // 运行期随时启用或禁用任意物理节点（不能对 Project 根调用；状态未变时返回 false）
    public bool SetNodeEnabled(TopologyAddress address, bool enabled);
    public event Action<TopologyTree, TopologyNodeEnabledChangedEventArgs>? NodeEnabledChanged;

    public IEnumerable<TopologyNode> GetAllNodes(bool enabledOnly = false);
    public IEnumerable<TopologyNode> GetNodes(TopologyLevel level, bool enabledOnly = false);
    public IEnumerable<TopologyNode> GetDescendants(
        TopologyAddress rootAddress, TopologyLevel? targetLevel = null, bool enabledOnly = false);
    public IEnumerable<TopologyNode> GetAncestors(TopologyAddress address);

    // 规则阵列快捷生成
    public static TopologyTree CreateUniform(
        int cabinets, int layersPerCabinet = 0, int slotsPerLayer = 0,
        int fixturesPerSlot = 0, int productsPerFixture = 0);

    public static TopologyTree CreateUniform(
        TopologyMiddleLevels middleLevels, params ReadOnlySpan<int> countsPerChildLevel);
}
```

### 3.4 构建器：`TopologyBuilder`

不规则布局（如不同柜体层数不同，或者加载项目时某些工位初始就是禁用状态）统一走 `TopologyBuilder`，按顺序自动分配 `1..N` 连续序号，超限（`> 128`）或往产品位下挂子节点时当场报错拦截：

```csharp
// 例 1：四层全部禁用，16 个产品位直接挂在项目下 (P1..P16)
var simpleTree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 16);

// 例 2：只启用“柜体”和“层”，构建不规则树并预设初始禁用工位
var builder = new TopologyBuilder(TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer);
var cabinet1 = builder.AddChild();              // C1
var layer1 = cabinet1.AddChild();               // C1.L1
layer1.AddChild();                              // C1.L1.P1 (启用)
layer1.AddChild(isEnabled: false);              // C1.L1.P2 (初始禁用)

var layer2 = cabinet1.AddChild(isEnabled: false); // C1.L2 (整层初始禁用)
layer2.AddChildren(4);                          // C1.L2.P1..P4 (受父层影响 IsEnabled 为 false)

var tree = builder.Build();                     // 结构从此锁定
```

---

## 4. 外层模块怎么接入

核心层保持纯粹，外部模块统一拿 `TopologyAddress` 和 `TopologyTree` 对接：

- **项目配置与启动层**：新建或加载项目配置时，读取该项目启用的中间层（`TopologyMiddleLevels`）、各层节点数量以及上次保存的禁用节点列表，用 `TopologyBuilder` 生成 `TopologyTree` 交给项目持有。
- **硬件映射层**：维护一张“物理位置 → 硬件通道/从站地址”的映射表（如 `Dictionary<TopologyAddress, ...>`），把拓扑坐标和 [硬件连接模块](connectivity.md) 里的通道关联起来，核心层两边完全解耦。
- **业务模块**：调度测试或采集时，调 `tree.GetNodes(TopologyLevel.Product, enabledOnly: true)` 直接拿到所有当前可用的产品位（已禁用的父节点会整棵子树跳过）；订阅 `NodeEnabledChanged`，一旦某个正在待命或准备测试的位置被禁用，及时跳过或做业务收尾。
- **UI 层**：
  - 自己维护 `TopologyAddress` 到自定义显示名/备注的映射；
  - 渲染节点时，`node.IsSelfEnabled` 用来显示该节点自身的启用开关状态，`node.IsEnabled` 用来决定该位置在界面上是否可用/置灰；
  - 用户点击启用/禁用时调 `tree.SetNodeEnabled(address, enabled)`；收到 `NodeEnabledChanged` 回调后由 UI 层切回界面线程，读取 `EffectiveChangedNodes`（或对应节点的最新属性）刷新界面。

---

## 5. 本期已确认范围

- **本期包含**：
  - 六层拓扑定义与单父节点 `0 ~ 128` 连续不跳号约束（产品位子节点恒为 `0`）；
  - 构建期中间四层自由裁剪（含四层全禁用时产品位直挂项目 `P1 ~ P128`），生成后物理结构不可变；
  - 自适应全部 16 种裁剪组合的 `TopologyAddress`（含字符串格式化、解析与上下级推导）；
  - 全五层物理节点的运行期动态单节点启用/禁用（线程安全、级联生效、恢复父节点不误开单独禁用的子节点、变更事件通知）及完整单元测试。
- **本期不做**：
  - 拓扑树生成后的动态增删节点或动态切换层级裁剪（物理结构有变时需按新项目配置重新构建拓扑树）；
  - 拓扑与启停状态的持久化读写（JSON / 数据库存档归外层项目配置模块）；
  - 硬件通道映射与界面显示名称管理（归外层模块按 `TopologyAddress` 关联）。
