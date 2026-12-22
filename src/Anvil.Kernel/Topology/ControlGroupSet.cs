using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Anvil.Kernel.Topology;

/// <summary>绑定单棵拓扑树的纯静态控制组集合（不可跨项目）。</summary>
public sealed class ControlGroupSet
{
    private readonly NodeAllocation[] _allocationsByFlatIndex;
    private readonly FrozenDictionary<string, ControlGroup> _groupsById;

    internal ControlGroupSet(
        TopologyTree tree,
        ImmutableArray<ControlGroup> groups,
        NodeAllocation[] allocationsByFlatIndex,
        int assignedNodeCount,
        int unassignedNodeCount)
    {
        Tree = tree;
        Groups = groups;
        _allocationsByFlatIndex = allocationsByFlatIndex;
        AssignedNodeCount = assignedNodeCount;
        UnassignedNodeCount = unassignedNodeCount;
        _groupsById = groups.ToFrozenDictionary(static g => g.Id, StringComparer.Ordinal);

        foreach (var group in groups)
        {
            group.BindOwnerSet(this);
        }
    }

    public TopologyTree Tree { get; }

    public ImmutableArray<ControlGroup> Groups { get; }

    /// <summary>已分配进控制组的物理节点总数。</summary>
    public int AssignedNodeCount { get; }

    /// <summary>打上 Unassigned 标记的未分配物理节点总数。</summary>
    public int UnassignedNodeCount { get; }

    public bool TryGetGroup(string groupId, [NotNullWhen(true)] out ControlGroup? group)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        return _groupsById.TryGetValue(groupId, out group);
    }

    public ControlGroup GetGroup(string groupId) =>
        TryGetGroup(groupId, out var group)
            ? group
            : throw new KeyNotFoundException($"Control group '{groupId}' does not exist.");

    /// <summary>获取指定节点的静态分配标记与所属控制组。</summary>
    public NodeAllocation GetAllocation(TopologyNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!Tree.OwnsNode(node))
        {
            throw new ArgumentException("Node does not belong to this ControlGroupSet's tree.", nameof(node));
        }

        return _allocationsByFlatIndex[node.FlatIndex];
    }

    /// <summary>获取指定坐标的静态分配标记与所属控制组。</summary>
    public NodeAllocation GetAllocation(TopologyAddress address) =>
        _allocationsByFlatIndex[Tree.GetNode(address).FlatIndex];

    public bool TryGetOwningGroup(TopologyAddress address, [NotNullWhen(true)] out ControlGroup? group)
    {
        group = GetAllocation(address).Group;
        return group is not null;
    }

    public bool IsAssigned(TopologyAddress address) => GetAllocation(address).IsAssigned;

    public bool IsUnassigned(TopologyAddress address) => GetAllocation(address).IsUnassigned;

    /// <summary>按前序枚举所有标记为未分配的物理节点。</summary>
    public IEnumerable<TopologyNode> GetUnassignedNodes(TopologyLevel? level = null)
    {
        if (level.HasValue)
        {
            TopologyRules.EnsureDefined(level.Value, nameof(level));
            if (level.Value == TopologyLevel.Project || !Tree.IsLevelEnabled(level.Value))
            {
                return [];
            }

            return EnumerateUnassignedByLevel(level.Value);
        }

        return EnumerateAllUnassigned();
    }

    /// <summary>生成全部物理节点均未分配的空控制组集合。</summary>
    public static ControlGroupSet CreateAllUnassigned(TopologyTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return new ControlGroupSetBuilder(tree).Build();
    }

    private IEnumerable<TopologyNode> EnumerateAllUnassigned()
    {
        foreach (var node in Tree.GetAllNodes())
        {
            if (_allocationsByFlatIndex[node.FlatIndex].IsUnassigned)
            {
                yield return node;
            }
        }
    }

    private IEnumerable<TopologyNode> EnumerateUnassignedByLevel(TopologyLevel level)
    {
        foreach (var node in Tree.GetNodes(level))
        {
            if (_allocationsByFlatIndex[node.FlatIndex].IsUnassigned)
            {
                yield return node;
            }
        }
    }
}
