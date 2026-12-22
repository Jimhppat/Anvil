using System.Collections.Immutable;

namespace Anvil.Kernel.Topology;

/// <summary>静态控制组集合构建器（执行非空、去重与跨组互斥校验）。</summary>
public sealed class ControlGroupSetBuilder
{
    private readonly List<PendingGroup> _groups = [];
    private readonly HashSet<string> _groupIds = new(StringComparer.Ordinal);
    private readonly string?[] _ownerGroupIdByFlatIndex;

    public ControlGroupSetBuilder(TopologyTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        Tree = tree;
        _ownerGroupIdByFlatIndex = new string?[tree.TotalNodeCount];
    }

    public TopologyTree Tree { get; }

    public int GroupCount => _groups.Count;

    /// <summary>添加一个控制组（至少包含一个物理节点，且不与其他组重叠）。</summary>
    public ControlGroupSetBuilder AddGroup(
        string groupId,
        IEnumerable<TopologyAddress> assignedNodes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentNullException.ThrowIfNull(assignedNodes);

        if (_groupIds.Contains(groupId))
        {
            throw new InvalidOperationException($"Control group '{groupId}' already exists.");
        }

        var compressedRoots = ValidateAndCompressRoots(groupId, assignedNodes);
        ClaimNodesOrThrow(groupId, compressedRoots);

        _groupIds.Add(groupId);
        _groups.Add(new PendingGroup(groupId, compressedRoots));
        return this;
    }

    /// <summary>生成纯静态控制组集合，未进组节点标记为未分配。</summary>
    public ControlGroupSet Build()
    {
        var allocations = new NodeAllocation[Tree.TotalNodeCount];
        var builtGroups = ImmutableArray.CreateBuilder<ControlGroup>(_groups.Count);
        var assignedTotal = 0;

        foreach (var pending in _groups)
        {
            var group = BuildSingleGroup(pending, allocations);
            builtGroups.Add(group);
            assignedTotal += group.TotalNodeCount;
        }

        // 根节点标 None，未进组物理节点标为未分配。
        var unassignedTotal = 0;
        foreach (var node in Tree.GetAllNodes())
        {
            if (node.IsRoot)
            {
                allocations[node.FlatIndex] = new NodeAllocation(NodeAllocationKind.None, null);
            }
            else if (!allocations[node.FlatIndex].IsAssigned)
            {
                allocations[node.FlatIndex] = new NodeAllocation(NodeAllocationKind.Unassigned, null);
                unassignedTotal++;
            }
        }

        return new ControlGroupSet(
            Tree,
            builtGroups.MoveToImmutable(),
            allocations,
            assignedTotal,
            unassignedTotal);
    }

    private ImmutableArray<TopologyAddress> ValidateAndCompressRoots(
        string groupId,
        IEnumerable<TopologyAddress> assignedNodes)
    {
        var sortedUnique = new SortedSet<TopologyAddress>();
        foreach (var address in assignedNodes)
        {
            if (!address.Level.IsPhysical())
            {
                throw new InvalidOperationException(
                    $"Cannot assign project root '{address}' to control group '{groupId}'.");
            }

            if (!Tree.Contains(address))
            {
                throw new KeyNotFoundException(
                    $"Topology node '{address}' does not exist in this project's topology tree.");
            }

            sortedUnique.Add(address);
        }

        if (sortedUnique.Count == 0)
        {
            throw new ArgumentException(
                $"Control group '{groupId}' must contain at least one physical node.",
                nameof(assignedNodes));
        }

        // 按前序归约同组冗余子节点，只保留顶层分配根。
        var roots = ImmutableArray.CreateBuilder<TopologyAddress>(sortedUnique.Count);
        TopologyAddress? lastKept = null;
        foreach (var candidate in sortedUnique)
        {
            if (lastKept.HasValue && lastKept.Value.IsAncestorOf(candidate))
            {
                continue;
            }

            roots.Add(candidate);
            lastKept = candidate;
        }

        return roots.ToImmutable();
    }

    private void ClaimNodesOrThrow(string groupId, ImmutableArray<TopologyAddress> roots)
    {
        // 先检查无跨组冲突再写入，保证失败不留脏状态。
        foreach (var root in roots)
        {
            var rootNode = Tree.GetNode(root);
            EnsureUnclaimed(groupId, root, rootNode);
            foreach (var descendant in rootNode.GetDescendants())
            {
                EnsureUnclaimed(groupId, root, descendant);
            }
        }

        foreach (var root in roots)
        {
            var rootNode = Tree.GetNode(root);
            _ownerGroupIdByFlatIndex[rootNode.FlatIndex] = groupId;
            foreach (var descendant in rootNode.GetDescendants())
            {
                _ownerGroupIdByFlatIndex[descendant.FlatIndex] = groupId;
            }
        }
    }

    private void EnsureUnclaimed(string groupId, TopologyAddress requestedRoot, TopologyNode checkNode)
    {
        var existingOwner = _ownerGroupIdByFlatIndex[checkNode.FlatIndex];
        if (existingOwner is not null)
        {
            throw new InvalidOperationException(
                $"Cannot assign '{requestedRoot}' to control group '{groupId}' because node '{checkNode.Address}' already belongs to control group '{existingOwner}'.");
        }
    }

    private ControlGroup BuildSingleGroup(PendingGroup pending, NodeAllocation[] allocations)
    {
        var countsByLevel = new int[TopologyRules.LevelCount];
        var total = 0;

        foreach (var root in pending.AssignedRoots)
        {
            var rootNode = Tree.GetNode(root);
            countsByLevel[(int)rootNode.Level]++;
            total++;
            foreach (var descendant in rootNode.GetDescendants())
            {
                countsByLevel[(int)descendant.Level]++;
                total++;
            }
        }

        var group = new ControlGroup(pending.Id, Tree, pending.AssignedRoots, countsByLevel, total);

        foreach (var root in pending.AssignedRoots)
        {
            var rootNode = Tree.GetNode(root);
            allocations[rootNode.FlatIndex] = new NodeAllocation(NodeAllocationKind.AssignedRoot, group);
            foreach (var descendant in rootNode.GetDescendants())
            {
                allocations[descendant.FlatIndex] = new NodeAllocation(NodeAllocationKind.AssignedInherited, group);
            }
        }

        return group;
    }

    private readonly record struct PendingGroup(string Id, ImmutableArray<TopologyAddress> AssignedRoots);
}
