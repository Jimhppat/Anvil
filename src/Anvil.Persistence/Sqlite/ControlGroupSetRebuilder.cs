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

/// <summary>校验控制组定义与数据库分配行并构建静态控制组集合。</summary>
internal static class ControlGroupSetRebuilder
{
    internal static ProjectControlGroups BuildFromDefinitions(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<ControlGroupDefinition> groups)
    {
        if (groups.Count == 0)
        {
            throw new ArgumentException("提交控制组分配时至少需要包含 1 个控制组。", nameof(groups));
        }

        var builder = new ControlGroupSetBuilder(tree);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalizedIds = new string[groups.Count];
        var normalizedNames = new string[groups.Count];

        for (var i = 0; i < groups.Count; i++)
        {
            var def = groups[i] ?? throw new ArgumentException("控制组定义不能为空。", nameof(groups));
            var trimmedId = SqliteTopologyDatabase.NormalizeRequiredText(def.Id, nameof(groups));
            var trimmedName = SqliteTopologyDatabase.NormalizeRequiredText(def.Name, nameof(groups));
            ArgumentNullException.ThrowIfNull(def.AssignedNodes, nameof(groups));

            if (!seenNames.Add(trimmedName))
            {
                throw new InvalidOperationException($"项目 {projectId} 中已存在同名控制组「{trimmedName}」。");
            }

            normalizedIds[i] = trimmedId;
            normalizedNames[i] = trimmedName;
            builder.AddGroup(trimmedId, def.AssignedNodes);
        }

        var groupSet = builder.Build();
        var projectGroups = ImmutableArray.CreateBuilder<ProjectControlGroup>(groups.Count);
        for (var i = 0; i < groups.Count; i++)
        {
            var id = normalizedIds[i];
            projectGroups.Add(new ProjectControlGroup(id, normalizedNames[i], groupSet.GetGroup(id)));
        }

        return new ProjectControlGroups(projectId, projectGroups.MoveToImmutable(), groupSet);
    }

    internal static ProjectControlGroups Rebuild(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<StoredControlGroupRow> groupRows,
        IReadOnlyList<StoredNodeAllocationRow> allocationRows)
    {
        if (groupRows.Count == 0)
        {
            throw new InvalidDataException($"项目 {projectId} 缺少已持久化的控制组记录。");
        }

        var expectedPhysicalCount = tree.TotalNodeCount - 1;
        if (allocationRows.Count != expectedPhysicalCount)
        {
            throw new InvalidDataException(
                $"项目 {projectId} 期望 {expectedPhysicalCount} 条节点分配记录，实际为 {allocationRows.Count} 条。");
        }

        var parsedByAddress = ParseAllocations(projectId, tree, allocationRows, out var rootsByGroupId);
        var groupSet = BuildValidatedGroupSet(projectId, tree, groupRows, rootsByGroupId);
        VerifyEveryPhysicalNodeMatches(projectId, tree, groupSet, parsedByAddress);

        var projectGroups = ImmutableArray.CreateBuilder<ProjectControlGroup>(groupRows.Count);
        foreach (var row in groupRows)
        {
            var trimmedId = row.Id.Trim();
            projectGroups.Add(new ProjectControlGroup(trimmedId, row.Name.Trim(), groupSet.GetGroup(trimmedId)));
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
                throw new InvalidDataException($"项目 {projectId} 包含非法节点分配坐标 {row.Address}。");
            }

            var kind = ParseKind(projectId, row.Address, row.AllocationKind, row.GroupId);
            var normalizedGroupId = row.GroupId?.Trim();
            if (!parsedByAddress.TryAdd(address, new ParsedAllocation(kind, normalizedGroupId)))
            {
                throw new InvalidDataException($"项目 {projectId} 存在重复的节点分配记录 {address}。");
            }

            if (kind == NodeAllocationKind.AssignedRoot)
            {
                if (!rootsByGroupId.TryGetValue(normalizedGroupId!, out var list))
                {
                    list = [];
                    rootsByGroupId[normalizedGroupId!] = list;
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
                $"项目 {projectId} 节点 {rawAddress} 的分配状态 {rawKind}（组 {groupId}）已损坏。");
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
                throw new InvalidDataException($"项目 {projectId} 存在标识或名称为空的控制组记录。");
            }

            var trimmedId = row.Id.Trim();
            var trimmedName = row.Name.Trim();
            if (!seenGroups.Add(trimmedId) || !seenNames.Add(trimmedName))
            {
                throw new InvalidDataException($"项目 {projectId} 存在重复的控制组标识或名称「{trimmedName}」。");
            }

            if (!rootsByGroupId.TryGetValue(trimmedId, out var roots) || roots.Count == 0)
            {
                throw new InvalidDataException($"项目 {projectId} 控制组 {trimmedId} 缺少顶层分配节点。");
            }

            try
            {
                builder.AddGroup(trimmedId, roots);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                throw new InvalidDataException(
                    $"项目 {projectId} 控制组 {trimmedId} 校验失败：{ex.Message}",
                    ex);
            }
        }

        if (rootsByGroupId.Count != seenGroups.Count)
        {
            throw new InvalidDataException($"项目 {projectId} 存在指向未知控制组的顶层分配记录。");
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
                throw new InvalidDataException($"项目 {projectId} 在节点 {node.Address} 处的分配状态不一致。");
            }
        }
    }

    private readonly record struct ParsedAllocation(NodeAllocationKind Kind, string? GroupId);
}
