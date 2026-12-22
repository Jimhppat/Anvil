namespace Anvil.Kernel.Topology;

/// <summary>拓扑节点在控制组中的静态资源分配标记。</summary>
public enum NodeAllocationKind : byte
{
    /// <summary>项目逻辑根节点（ROOT），不参与物理控制组分配。</summary>
    None = 0,

    /// <summary>未分配到任何控制组的物理节点。</summary>
    Unassigned = 1,

    /// <summary>作为顶层节点被显式分配进控制组。</summary>
    AssignedRoot = 2,

    /// <summary>因上级父节点进组而自动跟随进入控制组。</summary>
    AssignedInherited = 3,
}

/// <summary>单个拓扑节点的静态控制组归属信息。</summary>
public readonly record struct NodeAllocation(
    NodeAllocationKind Kind,
    ControlGroup? Group)
{
    public bool IsAssigned => Group is not null;
    public bool IsUnassigned => Kind == NodeAllocationKind.Unassigned;
}
