using System.Collections.Immutable;

namespace Anvil.Kernel.Topology;

/// <summary>纯静态不可变的控制组（至少包含一个物理节点）。</summary>
public sealed class ControlGroup
{
    private readonly int[] _countsByLevel;
    private ControlGroupSet? _ownerSet;

    internal ControlGroup(
        string id,
        TopologyTree tree,
        ImmutableArray<TopologyAddress> assignedRoots,
        int[] countsByLevel,
        int totalNodeCount)
    {
        Id = id;
        Tree = tree;
        AssignedRoots = assignedRoots;
        _countsByLevel = countsByLevel;
        TotalNodeCount = totalNodeCount;
    }

    public string Id { get; }

    public TopologyTree Tree { get; }

    /// <summary>显式分配进本组的顶层节点坐标（按前序排列）。</summary>
    public ImmutableArray<TopologyAddress> AssignedRoots { get; }

    /// <summary>本组包含的物理节点总数（含顶层节点与全部继承子节点）。</summary>
    public int TotalNodeCount { get; }

    internal void BindOwnerSet(ControlGroupSet ownerSet) => _ownerSet = ownerSet;

    public int GetNodeCount(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        return _countsByLevel[(int)level];
    }

    public bool Contains(TopologyNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return Tree.OwnsNode(node) && ReferenceEquals(_ownerSet!.GetAllocation(node).Group, this);
    }

    public bool Contains(TopologyAddress address) =>
        Tree.TryGetNode(address, out var node)
        && ReferenceEquals(_ownerSet!.GetAllocation(node).Group, this);

    /// <summary>按前序枚举本组全部节点（顶层分配节点及其全部子孙）。</summary>
    public IEnumerable<TopologyNode> GetAllNodes()
    {
        foreach (var rootAddress in AssignedRoots)
        {
            var rootNode = Tree.GetNode(rootAddress);
            yield return rootNode;
            foreach (var descendant in rootNode.GetDescendants())
            {
                yield return descendant;
            }
        }
    }

    /// <summary>按前序枚举本组指定层级的全部静态节点。</summary>
    public IEnumerable<TopologyNode> GetNodes(TopologyLevel level)
    {
        TopologyRules.EnsureDefined(level, nameof(level));
        if (level == TopologyLevel.Project || !Tree.IsLevelEnabled(level))
        {
            yield break;
        }

        foreach (var rootAddress in AssignedRoots)
        {
            var rootNode = Tree.GetNode(rootAddress);
            if (rootNode.Level == level)
            {
                yield return rootNode;
            }
            else if (rootNode.Level < level)
            {
                foreach (var descendant in rootNode.GetDescendants(level))
                {
                    yield return descendant;
                }
            }
        }
    }

    /// <summary>联动动态启停状态，枚举本组当前有效启用的节点。</summary>
    public IEnumerable<TopologyNode> GetEnabledNodes(
        TopologyState state,
        TopologyLevel? targetLevel = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!ReferenceEquals(state.Tree, Tree))
        {
            throw new ArgumentException("TopologyState does not belong to this control group's tree.", nameof(state));
        }

        if (targetLevel.HasValue)
        {
            TopologyRules.EnsureDefined(targetLevel.Value, nameof(targetLevel));
            if (targetLevel.Value == TopologyLevel.Project || !Tree.IsLevelEnabled(targetLevel.Value))
            {
                return [];
            }
        }

        return EnumerateEnabledNodes(state, targetLevel);
    }

    private IEnumerable<TopologyNode> EnumerateEnabledNodes(
        TopologyState state,
        TopologyLevel? targetLevel)
    {
        foreach (var rootAddress in AssignedRoots)
        {
            var rootNode = Tree.GetNode(rootAddress);
            if (!state.IsEnabled(rootNode))
            {
                continue;
            }

            if (!targetLevel.HasValue)
            {
                yield return rootNode;
                foreach (var item in state.GetEnabledDescendants(rootAddress))
                {
                    yield return item;
                }
            }
            else if (rootNode.Level == targetLevel.Value)
            {
                yield return rootNode;
            }
            else if (rootNode.Level < targetLevel.Value)
            {
                foreach (var item in state.GetEnabledDescendants(rootAddress, targetLevel))
                {
                    yield return item;
                }
            }
        }
    }

    public override string ToString() => Id;
}
