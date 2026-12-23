# 物理拓扑与控制组 — 前端（UI）对接说明

| 项 | 内容 |
|---|---|
| 面向读者 | 前端 / 界面开发组（Avalonia、WPF 等 UI 层）与启动组装开发 |
| 后端状态 | 核心层（`Anvil.Kernel`）、应用门面层（`Anvil.Application`）与持久化层（`Anvil.Persistence`）均已就绪 |
| 底层设计 | 六层规则、控制组约束、动静分离与 SQLite 表结构见 [物理拓扑与控制组模块设计](topology.md) |

---

## 1. 对接边界（UI 组引什么、不引什么）

1. **项目引用**：UI 项目 **只引用 `src/Anvil.Kernel` 和 `src/Anvil.Application`**（两者均零第三方依赖），**不要引用 `Anvil.Persistence`（不碰 SQLite / Dapper）和 `Anvil.Hardware`**。
2. **UI 组只需要接 2 个现成入口，零树冲突算法、零数据库拼装**：
   - **`IProjectTopologyService`（项目总门面）**：一个接口包揽“项目列表、新建项目拓扑树、一键打开完整项目工作区 `ProjectWorkspace`、开启与提交控制组分配草稿、运行期切换单节点启用/禁用、删除项目”。
   - **`ControlGroupAllocationDraft`（控制组可视化分配草稿器）**：专门给“控制组分配页面”用的交互引擎——建组、改名、删组、勾选/取消节点、**直接算出树上每个节点的 6 种复选框交互状态**、实时统计未分配数量与【保存锁定】按钮校验全包圆。

```mermaid
flowchart LR
    Host["启动组装程序<br/>(注入 SqliteProjectTopologyService)"]
    UI["UI 项目<br/>(只引 Anvil.Kernel + Anvil.Application)"]
    App["Anvil.Application<br/>(IProjectTopologyService + ControlGroupAllocationDraft)"]
    Kernel["Anvil.Kernel<br/>(TopologyTree + ControlGroupSet + TopologyState)"]
    DB["Anvil.Persistence<br/>(SQLite + Dapper 实现)"]

    Host -.->|依赖注入 IProjectTopologyService| UI
    Host -.->|组装| DB
    UI -->|直接调用门面与草稿器| App
    UI -->|读树与状态| Kernel
    DB -.->|实现接口| App
    App --> Kernel
```

---

## 2. 总门面接口：`IProjectTopologyService` 与 `ProjectWorkspace`

命名空间：`Anvil.Application.Topology`

```csharp
public sealed record ProjectListItem(
    string Id,
    string Name,
    TopologyMiddleLevels MiddleLevels,
    bool IsControlGroupsLocked); // true: 已固化控制组；false: 待进入分配页配置控制组

public sealed class ProjectWorkspace
{
    public string Id { get; }
    public string Name { get; }
    public TopologyTree Tree { get; }                 // 静态物理拓扑树（永不可变）
    public TopologyState State { get; }               // 动态单节点启停状态（随时切换并持久记忆）
    public ProjectControlGroups? ControlGroups { get; } // 已锁定的静态控制组（未配置前为 null）
    public bool IsControlGroupsLocked { get; }        // true 时控制组页面为只读展示态
}

public interface IProjectTopologyService
{
    Task<IReadOnlyList<ProjectListItem>> ListProjectsAsync(CancellationToken cancellationToken = default);

    // 第 1 步：新建项目并固化静态物理拓扑树
    Task<ProjectWorkspace> CreateProjectAsync(
        string name, TopologyTree tree, string? projectId = null, CancellationToken cancellationToken = default);

    // 打开已有项目的完整工作区（静态树 + 控制组 + 上次记住的禁用节点一次装好）
    Task<ProjectWorkspace> OpenProjectAsync(string projectId, CancellationToken cancellationToken = default);

    // 第 2 步：当 workspace.IsControlGroupsLocked == false 时，开启可视化分配草稿
    ControlGroupAllocationDraft CreateAllocationDraft(ProjectWorkspace workspace);

    // 确认无误后一次性提交落库锁定（成功后 workspace.IsControlGroupsLocked 自动变为 true）
    Task<ProjectControlGroups> CommitAllocationDraftAsync(
        ProjectWorkspace workspace, ControlGroupAllocationDraft draft, CancellationToken cancellationToken = default);

    // 运行期切换任意物理节点启用/禁用（先落盘 SQLite 再同步 workspace.State 并触发 StateChanged）
    Task<bool> SetNodeEnabledAsync(
        ProjectWorkspace workspace, TopologyAddress address, bool enabled, CancellationToken cancellationToken = default);

    Task<bool> DeleteProjectAsync(string projectId, CancellationToken cancellationToken = default);
}
```

---

## 3. “控制组分配可视化页面”对接指南（`ControlGroupAllocationDraft`）

### 3.1 页面两种模式判断
打开 `ProjectWorkspace` 后先看 `workspace.IsControlGroupsLocked`：
- **`false`（尚未锁定控制组）**：调 `var draft = service.CreateAllocationDraft(workspace)` 进入**交互分配模式**；
- **`true`（已保存锁定）**：控制组属于静态资源，直接读取 `workspace.ControlGroups` 进入**静态只读查看模式**（隐藏建组/勾选编辑按钮，按 `GroupSet.GetAllocation(node)` 展示所属组名或 `Unassigned` 未分配标签）。

### 3.2 左侧“控制组列表”操作方法
- **新建控制组**：`draft.CreateGroup(name)`（自动 Trim 首尾空白；若为空或与本项目已有组重名，抛 `InvalidOperationException`）。
- **重命名控制组**：`draft.RenameGroup(groupId, newName)`（同样自动拦截重名）。
- **删除控制组**：`draft.RemoveGroup(groupId)`（自动把该组占用的全部节点释放回空闲未分配）。
- **清空组内节点**：`draft.ClearGroupNodes(groupId)`。
- **查询所有草稿组**：`draft.GetGroups()`（返回每组的 `Id`、`Name`、`AssignedRoots`、`TotalNodeCount`、`ProductCount`）。

### 3.3 右侧“拓扑树勾选”与 6 种节点 UI 状态直出表

当用户在左侧选中当前正在编辑的控制组 `activeGroupId`（若左侧暂未选中任何组，可传 `null`）时，调用 `draft.GetTreeUiStates(activeGroupId)` 或单点查询 `draft.GetNodeUiState(address, activeGroupId)`，前端直接按返回的 `DraftNodeUiState` 渲染复选框与角标，**无需在前端写任何父子遍历逻辑**：

| `ui.State` 枚举值 | 复选框外观 | 可点勾选 `ui.CanAssign` | 可点取消 `ui.CanUnassign` | 前端展示文案与点击行为 |
|---|---|---|---|---|
| `NotApplicable` | 不显示复选框 | `false` | `false` | 项目根节点 `ROOT`，不参与分配 |
| **`Available`** | `☐` 未勾选 | `true`（未选激活组时为 `false`） | `false` | 空闲（未分配）；点击调 `draft.AssignNode(activeGroupId, addr)` |
| **`SelectedRoot`** | `☑` 已勾选 | `false` | **`true`** | 本组直接勾选节点；点击调 `draft.UnassignNode(activeGroupId, addr)` 取消 |
| **`SelectedInherited`** | `☑` 置灰已勾 | `false` | `false` | 随父节点自动进组（直接展示“继承自 `ui.InheritedFrom`”，不可单独抠除） |
| **`PartiallyInActiveGroup`** | `⊟` 半选框 | **`true`** | `false` | 下属含本组节点且无他组冲突；**点击调 `AssignNode` 自动升级为整包全选该父节点** |
| **`OwnedByOtherGroup`** | `☐` 置灰禁用 | `false` | `false` | 已被他组占用，直接展示角标 `[已分配: {ui.OwnerGroupName}]` |
| **`BlockedByOtherGroupDescendant`** | `⊟` 置灰半锁 | `false` | `false` | 下属含其他组节点，不可整包勾选，可展开下级勾选空闲子节点 |

### 3.4 底部统计与【保存并锁定】按钮绑定
- **统计面板直接绑属性**：
  - 产品位进度：`draft.AssignedProductCount` / `draft.UnassignedProductCount`
  - 全物理节点进度：`draft.AssignedNodeCount` / `draft.UnassignedNodeCount`
  - 未分配节点清单预览：`draft.GetUnassignedNodes(TopologyLevel.Product)`
- **【保存并锁定】按钮防呆校验**：
  每次 `draft.Changed` 事件触发时，调一次 `var check = draft.Validate()`：
  - 按钮 `IsEnabled = check.CanCommit`（若当前 0 个控制组，或存在 0 节点的空控制组，`CanCommit` 为 `false`，`check.Errors` 直接给出中文提示原因）；
  - 点击按钮时调用 `await service.CommitAllocationDraftAsync(workspace, draft, ct)`，落库成功后 `workspace.IsControlGroupsLocked` 与 `draft.IsCommitted` 均自动变为 `true`（工作区与草稿实例同时冻结为只读态，防止旧引用继续修改），所有未进组节点在数据库中自动打上 `Unassigned` 标记。

---

## 4. 运行期：拓扑树展示与单节点启停规则

### 4.1 按 `workspace.Tree.MiddleLevels` 自适应层级布局
- `All`（四层全开）：左侧 `柜 → 层 → 槽 → 治具` 多级树 + 右侧产品位网格；
- 部分裁剪（如 `Cabinet | Layer`）：只渲染 `workspace.Tree.ActiveLevels` 中启用的层；
- **`None`（四层全禁用）**：隐藏左侧树，直接平铺渲染项目下的 `P1 .. P128` 产品位网格。

### 4.2 单节点启停三态展示与事件局部刷新
除 `ROOT` 外，五层物理节点随时可调用 `await service.SetNodeEnabledAsync(workspace, address, enabled, ct)` 禁用或手动恢复（不影响静态控制组归属）：

| `State.IsSelfEnabled(node)` | `State.IsEnabled(node)` | 界面展示 |
|---|---|---|
| `true` | `true` | **正常启用**（开关开，工位卡片高亮可用） |
| `false` | `false` | **自身已手动禁用**（开关关，重启仍记住此状态，**必须手动打开开关才恢复**） |
| `true` | `false` | **被上级连带停用**（开关开但整体置灰，提示“上级节点已停用”） |

线程与刷新注意：
- 订阅 `workspace.State.StateChanged`，回调里用 UI 框架 `Dispatcher` 切回界面线程，仅局部刷新 `args.TargetNode` 和 `args.EffectiveChangedNodes` 对应的工位格子；关闭页面时务必 `-=` 取消订阅。

---

## 5. 前端无数据库独立联调样板（纯内存直接跑）

UI 组开发“控制组分配可视化页面”时，连数据库和服务实现都不需要启动，直接 `new ControlGroupAllocationDraft` 就能联调全部 6 种树交互状态：

```csharp
using Anvil.Application.Topology;
using Anvil.Kernel.Topology;

// 构造一棵 2 柜 × 2 层 × 4 产品位的静态树，直接跑可视化分配草稿器
var tree = TopologyTree.CreateUniform(
    TopologyMiddleLevels.Cabinet | TopologyMiddleLevels.Layer,
    2, 2, 4);

var draft = new ControlGroupAllocationDraft("demo-proj", tree);
var gA = draft.CreateGroup("高温老化A组");
var gB = draft.CreateGroup("抽检B组");

draft.AssignNode(gA.Id, TopologyAddress.Parse("C1.L1.P1"));
draft.AssignNode(gB.Id, TopologyAddress.Parse("C1.L2.P1"));

// 拿到当前激活编辑 gA 时的整棵树节点 UI 状态，直接绑定树控件！
var treeUiNodes = draft.GetTreeUiStates(gA.Id);
var validation = draft.Validate(); // CanCommit == true
```

---

## 6. 启动程序组装（一行注入总门面）

在最终的启动工程里，只需初始化 SQLite 并把 `SqliteProjectTopologyService` 作为 `IProjectTopologyService` 注入给前端即可：

```csharp
using Anvil.Application.Topology;
using Anvil.Persistence.Sqlite;

var db = new SqliteTopologyDatabase("Data Source=anvil.db", logger);
await db.InitializeAsync(ct);

IProjectTopologyService topologyService = new SqliteProjectTopologyService(db, logger);
// 将 topologyService 注入给前端主窗口 / ViewModel 即可
```
