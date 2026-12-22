# 物理拓扑模块 — 前端（UI）与组装对接说明

| 项 | 内容 |
|---|---|
| 面向读者 | 前端 / 界面开发（Avalonia、WPF 等 UI 层）与项目启动组装开发 |
| 后端状态 | 核心层（`Anvil.Kernel`）与 SQLite + Dapper 持久化层（`Anvil.Persistence`）已就绪 |
| 底层设计 | 六层规则、动静分离原理与数据库表结构见 [物理拓扑模块设计](topology.md) |

---

## 1. 对接边界（前端引什么、不引什么）

1. **项目引用**：UI 项目 **只引用 `src/Anvil.Kernel`**（命名空间 `Anvil.Kernel.Topology`），**不要直接引用 `Anvil.Persistence`（不碰 SQLite / Dapper）和 `Anvil.Hardware`**。
2. **动静分离心智模型**：
   - **`TopologyTree`（静态骨架）**：项目创建好之后就永远不会变了。UI 打开项目时读一次 `TopologyTree` 就能把树形导航或工位矩阵画出来，运行期不需要监听任何“节点增删或层级变化”。
   - **`TopologyState`（动态启停遮罩）**：专门管树上各个物理节点（柜体、层、槽位、治具位、产品位）当前是启用还是禁用。节点一旦被禁用，重启软件也会记住禁用状态，**只有用户手动把禁用打开才会恢复启用**。
3. **持久化谁来做**：用户在界面点击“禁用 / 启用”开关时，UI 通过启动层注入的一个委托（如 `Func<TopologyAddress, bool, CancellationToken, Task>`）发起操作，底层由 `SqliteTopologyStateStore.SetNodeEnabledAsync` 先落库再改 `TopologyState`，随后触发 `StateChanged` 驱动界面刷新。

```mermaid
flowchart LR
    Host["启动 / 项目组装层<br/>(唯一同时引用 Kernel + Persistence + UI)"]
    UI["UI 层 (只依赖 Anvil.Kernel)"]
    Kernel["Anvil.Kernel.Topology<br/>(TopologyTree + TopologyState)"]
    DB["Anvil.Persistence<br/>(SQLite + Dapper)"]

    Host -.->|"传入 (项目名, Tree, State, 启停保存委托)"| UI
    Host -.->|创建与读写| DB
    UI -->|读静态结构 / 读启停状态 / 听 StateChanged| Kernel
    DB -.->|还原 Tree 与同步禁用表| Kernel
```

---

## 2. 界面怎么根据裁剪层级决定布局

项目在创建时可选启用哪些中间层（`tree.MiddleLevels` / `tree.ActiveLevels`）。前端不要写死固定的 5 层树控件，直接按 `tree.ActiveLevels` 自适应渲染：

| `tree.MiddleLevels` 典型取值 | `tree.ActiveLevels` | 建议界面布局 | 产品位坐标样式 |
|---|---|---|---|
| `All`（四层全开） | `[Project, Cabinet, Layer, Slot, Fixture, Product]` | 左侧 `柜 → 层 → 槽 → 治具` 多级导航树 + 右侧产品位网格 | `C1.L2.S3.F1.P12` |
| `Cabinet \| Layer`（部分裁剪） | `[Project, Cabinet, Layer, Product]` | 左侧 `柜 → 层` 两级树 + 右侧该层的产品位网格 | `C1.L2.P12` |
| **`None`（四层全禁用）** | **`[Project, Product]`** | **隐藏左侧树，直接平铺展示项目下的 `P1 .. P128` 产品位网格** | **`P12`** |

常用读取方法：
- 判断某层在本项目是否存在：`tree.IsLevelEnabled(TopologyLevel.Slot)`
- 拿全部产品位画总览看板：`tree.GetNodes(TopologyLevel.Product)`
- 拿某个柜或某层下面的所有产品位：`tree.GetDescendants(selectedNode.Address, TopologyLevel.Product)`

---

## 3. 单节点启停的三种界面状态与开关规则

除了根节点 `Project`（`node.IsRoot == true`，不显示禁用开关、恒启用）外，其余五层物理节点都支持手动启用/禁用。

前端渲染任意物理节点 `node` 时，读取 `state.IsSelfEnabled(node)` 和 `state.IsEnabled(node)` 组合出以下 **3 种明确视觉状态**：

| `IsSelfEnabled` | `IsEnabled` | 界面含义 | 开关控件展示 | 工位卡片 / 树节点展示 | 用户点击开关的动作 |
|---|---|---|---|---|---|
| `true` | `true` | **正常启用** | 开启 | 正常高亮可用 | 调 `setEnabledAsync(node.Address, false)` 禁用该节点 |
| `false` | `false` | **自身已手动禁用** | **关闭**（建议带“已禁用”醒目标识） | 停用态（重启后仍保持此状态） | 调 `setEnabledAsync(node.Address, true)` **手动恢复启用** |
| `true` | `false` | **被上级连带停用** | 开启（可弱化展示） | 整体置灰，提示“因上级节点停用而暂停” | 若用户仍点关闭，可单独给该节点打上自身禁用标记（上级恢复后它仍保持禁用） |

> 关键防呆体验：当 `1号柜` 整体被禁用后，如果里面原本就有一个坏插座 `P3` 之前被单独禁用了（`IsSelfEnabled == false`），`P3` 上保留“自身已禁用”标识；等用户重新打开 `1号柜` 时，其他工位恢复正常，而 `P3` 依然保持禁用不会误开启。

---

## 4. 事件订阅、局部刷新与线程注意事项

1. **必须切回 UI 线程**：
   `state.StateChanged` 在内部锁外触发，可能来自后台异步任务线程。收到回调后请用 UI 框架的 `Dispatcher` 投递回界面线程再改绑定属性。
2. **用 `EffectiveChangedNodes` 做局部刷新，不要重绘整棵树**：
   `TopologyStateChangedEventArgs` 提供两个核心信息：
   - `TargetNode`：本次用户直接点击开关的那个节点（刷新它的 `IsSelfEnabled` 和 `IsEnabled`）；
   - `EffectiveChangedNodes`：本次因级联导致实际 `IsEnabled` 发生翻转的全部节点（例如禁用 `C1.L1` 时，列表里就是 `C1.L1` 及下面原本启用的产品位）。用 `Dictionary<TopologyAddress, NodeViewModel>` 查表局部更新这批节点即可，几千个工位也能瞬间刷新。
3. **关闭项目页面时取消订阅**：
   页面或项目视图销毁时务必执行 `state.StateChanged -= OnTopologyStateChanged`，避免内存泄漏。

### ViewModel 最小对接样板

```csharp
using Anvil.Kernel.Topology;

public sealed class TopologyNodeViewModel
{
    public TopologyNodeViewModel(TopologyNode node, TopologyState state)
    {
        Node = node;
        Refresh(state);
    }

    public TopologyNode Node { get; }
    public TopologyAddress Address => Node.Address;
    public bool CanToggle => !Node.IsRoot;

    public bool IsSelfEnabled { get; private set; }
    public bool IsEnabled { get; private set; }
    public bool IsCascadedDisabled => IsSelfEnabled && !IsEnabled;

    public void Refresh(TopologyState state)
    {
        IsSelfEnabled = state.IsSelfEnabled(Node);
        IsEnabled = state.IsEnabled(Node);
        // 在此处触发 UI 框架的 PropertyChanged 通知
    }
}

public sealed class ProjectTopologyViewModel : IDisposable
{
    private readonly TopologyState _state;
    private readonly Func<TopologyAddress, bool, CancellationToken, Task> _setNodeEnabledAsync;
    private readonly Action<Action> _postToUiThread;
    private readonly Dictionary<TopologyAddress, TopologyNodeViewModel> _viewModelsByAddress;

    public ProjectTopologyViewModel(
        string projectName,
        TopologyState state,
        Func<TopologyAddress, bool, CancellationToken, Task> setNodeEnabledAsync,
        Action<Action> postToUiThread)
    {
        ProjectName = projectName;
        _state = state;
        _setNodeEnabledAsync = setNodeEnabledAsync;
        _postToUiThread = postToUiThread;

        _viewModelsByAddress = state.Tree.GetAllNodes()
            .ToDictionary(n => n.Address, n => new TopologyNodeViewModel(n, state));

        _state.StateChanged += OnStateChanged;
    }

    public string ProjectName { get; }
    public TopologyTree Tree => _state.Tree;
    public IReadOnlyDictionary<TopologyAddress, TopologyNodeViewModel> Nodes => _viewModelsByAddress;

    public Task ToggleNodeAsync(TopologyAddress address, bool enabled, CancellationToken ct = default) =>
        _setNodeEnabledAsync(address, enabled, ct);

    public void Dispose() => _state.StateChanged -= OnStateChanged;

    private void OnStateChanged(TopologyState _, TopologyStateChangedEventArgs args) =>
        _postToUiThread(() =>
        {
            _viewModelsByAddress[args.TargetNode.Address].Refresh(_state);
            foreach (var changed in args.EffectiveChangedNodes)
            {
                _viewModelsByAddress[changed.Address].Refresh(_state);
            }
        });
}
```

---

## 5. 前端无数据库独立联调方法（Mock 数据）

前端组开发拓扑树、工位矩阵和禁用灰显交互时，**不需要建 SQLite 数据库**，直接用 `Anvil.Kernel.Topology` 就能在内存里造出各种裁剪形态的假项目：

```csharp
using Anvil.Kernel.Topology;

public static class MockTopologies
{
    // 场景 1：裁剪掉槽位和治具位（柜 -> 层 -> 产品位），并预设禁用第 2 层和 1 层 3 号工位
    public static (TopologyState State, Func<TopologyAddress, bool, CancellationToken, Task> Toggle) CreateCabinetLayerDemo()
    {
        var tree = TopologyTree.CreateUniform(
            TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
            2, 3, 8);

        var state = new TopologyState(tree,
        [
            TopologyAddress.Parse("C1.L2"),
            TopologyAddress.Parse("C1.L1.P3"),
        ]);

        Task ToggleAsync(TopologyAddress addr, bool enabled, CancellationToken _)
        {
            state.SetEnabled(addr, enabled);
            return Task.CompletedTask;
        }

        return (state, ToggleAsync);
    }

    // 场景 2：四层全部禁用，16 个产品位直接挂在项目下（P1..P16）
    public static (TopologyState State, Func<TopologyAddress, bool, CancellationToken, Task> Toggle) CreateDirectProductDemo()
    {
        var tree = TopologyTree.CreateUniform(TopologyMiddleLevels.None, 16);
        var state = new TopologyState(tree, [TopologyAddress.ForProduct(4)]);

        Task ToggleAsync(TopologyAddress addr, bool enabled, CancellationToken _)
        {
            state.SetEnabled(addr, enabled);
            return Task.CompletedTask;
        }

        return (state, ToggleAsync);
    }
}
```

---

## 6. 启动与项目管理层组装参考（前后端合流点）

在最终的启动组装工程里，把 `Anvil.Persistence`（SQLite + Dapper）和 UI `ProjectTopologyViewModel` 串起来只需下面几步：

```csharp
using Anvil.Persistence.Sqlite;

// 1. 程序启动时初始化 SQLite 库（幂等建表，开启 WAL 与外键）
var db = new SqliteTopologyDatabase("Data Source=anvil.db", loggerFactory.CreateLogger<SqliteTopologyDatabase>());
await db.InitializeAsync(ct);

var projectStore = new SqliteProjectTopologyStore(db);
var stateStore = new SqliteTopologyStateStore(db);

// 2. 打开指定项目：加载纯静态拓扑树 + 上次持久化的禁用状态
var project = await projectStore.GetAsync(projectId, ct);
var state = await stateStore.LoadStateAsync(project.Id, project.Tree, ct);

// 3. 交给前端 ViewModel（点击开关时先落库再改内存并触发界面局部刷新）
var vm = new ProjectTopologyViewModel(
    project.Name,
    state,
    (addr, enabled, token) => stateStore.SetNodeEnabledAsync(project.Id, state, addr, enabled, token),
    postToUiThread);
```
