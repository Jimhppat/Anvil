using System.Collections.Immutable;
using Anvil.Application.Topology;
using Anvil.Kernel.Topology;

namespace Anvil.Persistence.Sqlite;

internal sealed class StoredControlGroupRow
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
}

internal sealed class StoredNodeAllocationRow
{
    public string Address { get; init; } = "";
    public string AllocationKind { get; init; } = "";
    public string? GroupId { get; init; }
}

/// <summary>从数据库全量分配行校验并还原静态控制组集合。</summary>
internal static class ControlGroupSetRebuilder
{
    internal static ProjectControlGroups Rebuild(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<StoredControlGroupRow> groupRows,
        IReadOnlyList<StoredNodeAllocationRow> allocationRows)
    {
        if (groupRows.Count == 0)
        {
            throw new InvalidDataException($"Project '{projectId}' has no persisted control groups.");
        }

        var expectedPhysicalCount = tree.TotalNodeCount - 1;
        if (allocationRows.Count != expectedPhysicalCount)
        {
            throw new InvalidDataException(
                $"Project '{projectId}' expected {expectedPhysicalCount} node allocation row(s), got {allocationRows.Count}.");
        }

        var parsedByAddress = ParseAllocations(projectId, tree, allocationRows, out var rootsByGroupId);
        var groupSet = BuildValidatedGroupSet(projectId, tree, groupRows, rootsByGroupId);
        VerifyEveryPhysicalNodeMatches(projectId, tree, groupSet, parsedByAddress);

        var projectGroups = ImmutableArray.CreateBuilder<ProjectControlGroup>(groupRows.Count);
        foreach (var row in groupRows)
        {
            projectGroups.Add(new ProjectControlGroup(row.Id, row.Name, groupSet.GetGroup(row.Id)));
        }

        return new ProjectControlGroups(projectId, projectGroups.MoveToImmutable(), groupSet);
    }

    private static Dictionary<TopologyAddress, ParsedAllocation> ParseAllocations(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<StoredNodeAllocationRow> rows,
        out Dictionary<string, List<TopologyAddress>> rootsByGroupId)
    {
        var parsedByAddress = new Dictionary<TopologyAddress, ParsedAllocation>(rows.Count);
        rootsByGroupId = new Dictionary<string, List<TopologyAddress>>(StringComparer.Ordinal);

        foreach (var row in rows)
        {
            if (!TopologyAddress.TryParse(row.Address, out var address)
                || address.IsRoot
                || !tree.Contains(address))
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' contains invalid allocation node address '{row.Address}'.");
            }

            var kind = ParseKind(projectId, row.Address, row.AllocationKind, row.GroupId);
            if (!parsedByAddress.TryAdd(address, new ParsedAllocation(kind, row.GroupId)))
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' contains duplicate allocation row for '{address}'.");
            }

            if (kind == NodeAllocationKind.AssignedRoot)
            {
                if (!rootsByGroupId.TryGetValue(row.GroupId!, out var list))
                {
                    list = [];
                    rootsByGroupId[row.GroupId!] = list;
                }

                list.Add(address);
            }
        }

        return parsedByAddress;
    }

    private static NodeAllocationKind ParseKind(
        string projectId,
        string rawAddress,
        string rawKind,
        string? groupId)
    {
        var kind = rawKind switch
        {
            nameof(NodeAllocationKind.Unassigned) => NodeAllocationKind.Unassigned,
            nameof(NodeAllocationKind.AssignedRoot) => NodeAllocationKind.AssignedRoot,
            nameof(NodeAllocationKind.AssignedInherited) => NodeAllocationKind.AssignedInherited,
            _ => NodeAllocationKind.None,
        };

        var validGroupPairing = kind == NodeAllocationKind.Unassigned
            ? groupId is null
            : kind != NodeAllocationKind.None && !string.IsNullOrWhiteSpace(groupId);

        if (!validGroupPairing)
        {
            throw new InvalidDataException(
                $"Project '{projectId}' node '{rawAddress}' has corrupted allocation '{rawKind}' (group '{groupId}').");
        }

        return kind;
    }

    private static ControlGroupSet BuildValidatedGroupSet(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<StoredControlGroupRow> groupRows,
        Dictionary<string, List<TopologyAddress>> rootsByGroupId)
    {
        var builder = new ControlGroupSetBuilder(tree);
        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in groupRows)
        {
            if (string.IsNullOrWhiteSpace(row.Id) || string.IsNullOrWhiteSpace(row.Name))
            {
                throw new InvalidDataException($"Project '{projectId}' contains a control group with empty id or name.");
            }

            if (!seenGroups.Add(row.Id) || !seenNames.Add(row.Name.Trim()))
            {
                throw new InvalidDataException($"Project '{projectId}' contains duplicate control group id or name '{row.Name}'.");
            }

            if (!rootsByGroupId.TryGetValue(row.Id, out var roots) || roots.Count == 0)
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' control group '{row.Id}' has no AssignedRoot nodes.");
            }

            try
            {
                builder.AddGroup(row.Id, roots);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' control group '{row.Id}' failed validation: {ex.Message}",
                    ex);
            }
        }

        if (rootsByGroupId.Count != seenGroups.Count)
        {
            throw new InvalidDataException($"Project '{projectId}' has AssignedRoot rows referencing unknown groups.");
        }

        return builder.Build();
    }

    private static void VerifyEveryPhysicalNodeMatches(
        string projectId,
        TopologyTree tree,
        ControlGroupSet groupSet,
        Dictionary<TopologyAddress, ParsedAllocation> parsedByAddress)
    {
        foreach (var node in tree.GetAllNodes())
        {
            if (node.IsRoot)
            {
                continue;
            }

            var expected = groupSet.GetAllocation(node);
            if (!parsedByAddress.TryGetValue(node.Address, out var stored)
                || stored.Kind != expected.Kind
                || !string.Equals(stored.GroupId, expected.Group?.Id, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' allocation mismatch at node '{node.Address}'.");
            }
        }
    }

    private readonly record struct ParsedAllocation(NodeAllocationKind Kind, string? GroupId);
}
