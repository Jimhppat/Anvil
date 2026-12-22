using System.Collections.Immutable;
using Anvil.Kernel.Topology;

namespace Anvil.Application.Topology;

/// <summary>控制组可视化分配页中单个拓扑节点的交互状态。</summary>
public enum DraftNodeSelectionState : byte
{
    /// <summary>项目逻辑根节点 ROOT，不参与勾选。</summary>
    NotApplicable = 0,

    /// <summary>完全空闲未分配，可直接勾选进当前组。</summary>
    Available = 1,

    /// <summary>当前编辑组的顶层勾选节点，可点击取消勾选。</summary>
    SelectedRoot = 2,

    /// <summary>随当前编辑组父节点继承进组，不可单独取消。</summary>
    SelectedInherited = 3,

    /// <summary>下属含当前组节点且无他组节点，可点击升级整包勾选。</summary>
    PartiallyInActiveGroup = 4,

    /// <summary>已归属其他控制组，禁止勾选。</summary>
    OwnedByOtherGroup = 5,

    /// <summary>下属含其他控制组节点，禁止整包勾选但可展开选下级。</summary>
    BlockedByOtherGroupDescendant = 6,
}

/// <summary>单个拓扑节点在控制组分配页面上的完整展示模型。</summary>
public readonly record struct DraftNodeUiState(
    TopologyAddress Address,
    TopologyLevel Level,
    DraftNodeSelectionState State,
    string? OwnerGroupId,
    string? OwnerGroupName,
    TopologyAddress? InheritedFrom,
    bool CanAssign,
    bool CanUnassign);

/// <summary>草稿态单个控制组的只读视图。</summary>
public sealed record DraftControlGroup(
    string Id,
    string Name,
    ImmutableArray<TopologyAddress> AssignedRoots,
    int TotalNodeCount,
    int ProductCount);

/// <summary>控制组草稿提交前的防呆校验结果。</summary>
public readonly record struct DraftValidationResult(
    bool CanCommit,
    ImmutableArray<string> Errors);
