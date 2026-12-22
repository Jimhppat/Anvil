using Anvil.Kernel.Topology;

namespace Anvil.Application.Topology;

internal sealed class DraftMutableGroup(string id, string name)
{
    public string Id { get; } = id;
    public string Name { get; set; } = name;
    public SortedSet<TopologyAddress> Roots { get; } = [];
    public int TotalNodeCount { get; private set; }
    public int ProductCount { get; private set; }

    public void UpdateCounts(int total, int products)
    {
        TotalNodeCount = total;
        ProductCount = products;
    }

    public DraftControlGroup ToSnapshot() =>
        new(Id, Name, [.. Roots], TotalNodeCount, ProductCount);
}

/// <summary>计算拓扑节点在控制组草稿页的六种交互状态。</summary>
internal static class DraftTreeUiProjector
{
    internal static DraftNodeUiState ProjectNode(
        TopologyNode node,
        Dictionary<TopologyAddress, DraftMutableGroup> ownerByAddress,
        IReadOnlyList<DraftMutableGroup> groups,
        DraftMutableGroup? activeGroup)
    {
        if (node.IsRoot)
        {
            return new DraftNodeUiState(
                node.Address, node.Level, DraftNodeSelectionState.NotApplicable,
                null, null, null, CanAssign: false, CanUnassign: false);
        }

        if (ownerByAddress.TryGetValue(node.Address, out var owner))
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
