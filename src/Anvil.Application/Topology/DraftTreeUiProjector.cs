using System.Diagnostics.CodeAnalysis;
using Anvil.Kernel.Topology;

namespace Anvil.Application.Topology;

internal sealed class DraftMutableGroup(string id, string name)
{
    public string Id { get; } = id;
    public string Name { get; set; } = name;
    public SortedSet<TopologyAddress> Roots { get; } = [];
    public int TotalNodeCount { get; private set; }
    public int ProductCount { get; private set; }

    public void ClearRoots()
    {
        Roots.Clear();
        TotalNodeCount = 0;
        ProductCount = 0;
    }

    public void RecalculateCounts(TopologyTree tree)
    {
        var total = 0;
        var products = 0;
        foreach (var root in Roots)
        {
            var rootNode = tree.GetNode(root);
            total++;
            if (rootNode.Level == TopologyLevel.Product)
            {
                products++;
            }

            foreach (var descendant in rootNode.GetDescendants())
            {
                total++;
                if (descendant.Level == TopologyLevel.Product)
                {
                    products++;
                }
            }
        }

        TotalNodeCount = total;
        ProductCount = products;
    }

    public DraftControlGroup ToSnapshot() =>
        new(Id, Name, [.. Roots], TotalNodeCount, ProductCount);
}

/// <summary>管理草稿节点在各控制组间的归属映射与跨组冲突校验。</summary>
internal sealed class DraftNodeOwnership
{
    private readonly Dictionary<TopologyAddress, DraftMutableGroup> _ownerByAddress = [];

    public int AssignedCount => _ownerByAddress.Count;

    public bool IsAssigned(TopologyAddress address) => _ownerByAddress.ContainsKey(address);

    public bool TryGetOwner(
        TopologyAddress address,
        [NotNullWhen(true)] out DraftMutableGroup? owner) =>
        _ownerByAddress.TryGetValue(address, out owner);

    public void EnsureSubtreeAvailableFor(DraftMutableGroup targetGroup, TopologyNode targetNode)
    {
        CheckSingleOwner(targetGroup, targetNode.Address, targetNode.Address);
        foreach (var descendant in targetNode.GetDescendants())
        {
            CheckSingleOwner(targetGroup, targetNode.Address, descendant.Address);
        }
    }

    public void ReleaseGroup(TopologyTree tree, DraftMutableGroup group)
    {
        foreach (var root in group.Roots)
        {
            MarkSubtree(tree.GetNode(root), null);
        }
    }

    public void MarkSubtree(TopologyNode rootNode, DraftMutableGroup? owner)
    {
        SetSingleOwner(rootNode.Address, owner);
        foreach (var descendant in rootNode.GetDescendants())
        {
            SetSingleOwner(descendant.Address, owner);
        }
    }

    private void CheckSingleOwner(
        DraftMutableGroup targetGroup,
        TopologyAddress requested,
        TopologyAddress address)
    {
        if (_ownerByAddress.TryGetValue(address, out var existing) && !ReferenceEquals(existing, targetGroup))
        {
            throw new InvalidOperationException(
                $"无法将 {requested} 分配给「{targetGroup.Name}」：节点 {address} 已归属「{existing.Name}」。");
        }
    }

    private void SetSingleOwner(TopologyAddress address, DraftMutableGroup? owner)
    {
        if (owner is null)
        {
            _ownerByAddress.Remove(address);
        }
        else
        {
            _ownerByAddress[address] = owner;
        }
    }
}

/// <summary>计算拓扑节点在控制组草稿页的六种交互状态。</summary>
internal static class DraftTreeUiProjector
{
    internal static DraftNodeUiState ProjectNode(
        TopologyNode node,
        DraftNodeOwnership ownership,
        IReadOnlyList<DraftMutableGroup> groups,
        DraftMutableGroup? activeGroup)
    {
        if (node.IsRoot)
        {
            return new DraftNodeUiState(
                node.Address, node.Level, DraftNodeSelectionState.NotApplicable,
                null, null, null, CanAssign: false, CanUnassign: false);
        }

        if (ownership.TryGetOwner(node.Address, out var owner))
        {
            return BuildOwnedState(node, owner, activeGroup);
        }

        return BuildUnownedState(node, groups, activeGroup);
    }

    internal static TopologyAddress FindOwningRoot(DraftMutableGroup owner, TopologyAddress address)
    {
        var current = address.Parent;
        while (current.HasValue && !current.Value.IsRoot)
        {
            if (owner.Roots.Contains(current.Value))
            {
                return current.Value;
            }

            current = current.Value.Parent;
        }

        return address;
    }

    private static DraftNodeUiState BuildOwnedState(
        TopologyNode node,
        DraftMutableGroup owner,
        DraftMutableGroup? activeGroup)
    {
        var isRoot = owner.Roots.Contains(node.Address);
        var inheritedFrom = isRoot ? (TopologyAddress?)null : FindOwningRoot(owner, node.Address);

        if (activeGroup is not null && ReferenceEquals(owner, activeGroup))
        {
            var state = isRoot
                ? DraftNodeSelectionState.SelectedRoot
                : DraftNodeSelectionState.SelectedInherited;
            return new DraftNodeUiState(
                node.Address, node.Level, state, owner.Id, owner.Name,
                inheritedFrom, CanAssign: false, CanUnassign: isRoot);
        }

        return new DraftNodeUiState(
            node.Address, node.Level, DraftNodeSelectionState.OwnedByOtherGroup,
            owner.Id, owner.Name, inheritedFrom, CanAssign: false, CanUnassign: false);
    }

    private static DraftNodeUiState BuildUnownedState(
        TopologyNode node,
        IReadOnlyList<DraftMutableGroup> groups,
        DraftMutableGroup? activeGroup)
    {
        var hasActiveDescendant = false;
        foreach (var group in groups)
        {
            if (!group.Roots.Any(r => node.Address.IsAncestorOf(r)))
            {
                continue;
            }

            if (activeGroup is not null && ReferenceEquals(group, activeGroup))
            {
                hasActiveDescendant = true;
            }
            else
            {
                return new DraftNodeUiState(
                    node.Address, node.Level, DraftNodeSelectionState.BlockedByOtherGroupDescendant,
                    null, null, null, CanAssign: false, CanUnassign: false);
            }
        }

        var state = hasActiveDescendant
            ? DraftNodeSelectionState.PartiallyInActiveGroup
            : DraftNodeSelectionState.Available;

        return new DraftNodeUiState(
            node.Address, node.Level, state, null, null, null,
            CanAssign: activeGroup is not null, CanUnassign: false);
    }
}
