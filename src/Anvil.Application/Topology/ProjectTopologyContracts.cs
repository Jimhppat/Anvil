using System.Collections.Immutable;
using Anvil.Kernel.Topology;

namespace Anvil.Application.Topology;

/// <summary>项目列表条目（含控制组是否已固化锁定）。</summary>
public sealed record ProjectListItem(
    string Id,
    string Name,
    TopologyMiddleLevels MiddleLevels,
    bool IsControlGroupsLocked);

/// <summary>创建静态控制组时的输入定义（至少含一个物理节点）。</summary>
public sealed record ControlGroupDefinition(
    string Id,
    string Name,
    IReadOnlyList<TopologyAddress> AssignedNodes);

/// <summary>带名称的项目单个静态控制组。</summary>
public sealed record ProjectControlGroup(
    string Id,
    string Name,
    ControlGroup Group);

/// <summary>项目的完整静态控制组分配资源。</summary>
public sealed record ProjectControlGroups(
    string ProjectId,
    ImmutableArray<ProjectControlGroup> Groups,
    ControlGroupSet GroupSet);

/// <summary>已打开项目的完整运行工作区（供 UI 直接绑定）。</summary>
public sealed class ProjectWorkspace
{
    public ProjectWorkspace(
        string id,
        string name,
        TopologyTree tree,
        TopologyState state,
        ProjectControlGroups? controlGroups = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(state);

        if (!ReferenceEquals(tree, state.Tree))
        {
            throw new ArgumentException("TopologyState does not belong to the workspace tree.", nameof(state));
        }

        if (controlGroups is not null && !ReferenceEquals(tree, controlGroups.GroupSet.Tree))
        {
            throw new ArgumentException("ControlGroups do not belong to the workspace tree.", nameof(controlGroups));
        }

        Id = id;
        Name = name;
        Tree = tree;
        State = state;
        ControlGroups = controlGroups;
    }

    public string Id { get; }
    public string Name { get; }
    public TopologyTree Tree { get; }
    public TopologyState State { get; }
    public ProjectControlGroups? ControlGroups { get; private set; }

    /// <summary>该项目是否已完成静态控制组的提交锁定。</summary>
    public bool IsControlGroupsLocked => ControlGroups is not null;

    /// <summary>控制组持久化成功后，将工作区切换为锁定只读态。</summary>
    public void AttachLockedControlGroups(ProjectControlGroups controlGroups)
    {
        ArgumentNullException.ThrowIfNull(controlGroups);
        if (IsControlGroupsLocked)
        {
            throw new InvalidOperationException($"Control groups for project '{Id}' are already locked.");
        }

        if (controlGroups.ProjectId != Id || !ReferenceEquals(controlGroups.GroupSet.Tree, Tree))
        {
            throw new ArgumentException("ControlGroups do not match this project workspace.", nameof(controlGroups));
        }

        ControlGroups = controlGroups;
    }
}

/// <summary>面向 UI 层的项目拓扑与控制组统一应用门面。</summary>
public interface IProjectTopologyService
{
    Task<IReadOnlyList<ProjectListItem>> ListProjectsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>第 1 步：创建项目并固化静态物理拓扑树。</summary>
    Task<ProjectWorkspace> CreateProjectAsync(
        string name,
        TopologyTree tree,
        string? projectId = null,
        CancellationToken cancellationToken = default);

    /// <summary>打开项目完整工作区（静态树 + 控制组 + 禁用记忆）。</summary>
    Task<ProjectWorkspace> OpenProjectAsync(
        string projectId,
        CancellationToken cancellationToken = default);

    /// <summary>第 2 步：为未锁定控制组的项目开启可视化分配草稿。</summary>
    ControlGroupAllocationDraft CreateAllocationDraft(ProjectWorkspace workspace);

    /// <summary>校验并一次性提交锁定控制组分配草稿。</summary>
    Task<ProjectControlGroups> CommitAllocationDraftAsync(
        ProjectWorkspace workspace,
        ControlGroupAllocationDraft draft,
        CancellationToken cancellationToken = default);

    /// <summary>切换单个物理节点启停（落盘并同步内存状态）。</summary>
    Task<bool> SetNodeEnabledAsync(
        ProjectWorkspace workspace,
        TopologyAddress address,
        bool enabled,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteProjectAsync(
        string projectId,
        CancellationToken cancellationToken = default);
}
