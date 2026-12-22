using Anvil.Kernel.Topology;

namespace Anvil.Persistence.Sqlite;

internal sealed class StoredTopologyNodeRow
{
    public string Address { get; init; } = "";
    public string? ParentAddress { get; init; }
    public int Level { get; init; }
    public int LocalIndex { get; init; }
}

/// <summary>从数据库显式节点行校验并还原静态拓扑树。</summary>
internal static class TopologyTreeRebuilder
{
    internal static TopologyTree Rebuild(string projectId, int rawMiddleLevels, IReadOnlyList<StoredTopologyNodeRow> rows)
    {
        var middleLevels = (TopologyMiddleLevels)rawMiddleLevels;
        if (rawMiddleLevels is < 0 or > 15 || !TopologyRules.IsValidMiddleLevels(middleLevels))
        {
            throw new InvalidDataException(
                $"Project '{projectId}' has invalid middle_levels value '{rawMiddleLevels}'.");
        }

        if (rows.Count == 0)
        {
            throw new InvalidDataException($"Project '{projectId}' has no topology node rows.");
        }

        var childrenByParent = ParseAndGroupRows(projectId, rows, out var hasRoot);
        if (!hasRoot)
        {
            throw new InvalidDataException($"Project '{projectId}' is missing the ROOT topology node.");
        }

        var builder = new TopologyBuilder(middleLevels);
        PopulateChildren(projectId, builder.Root, childrenByParent);
        var tree = builder.Build();

        // 若存在孤儿行或断链环，重建节点数会少于数据库总行数。
        if (tree.TotalNodeCount != rows.Count)
        {
            throw new InvalidDataException(
                $"Project '{projectId}' contains {rows.Count - tree.TotalNodeCount} orphan or disconnected node row(s).");
        }

        return tree;
    }

    private static Dictionary<TopologyAddress, List<ParsedNodeRow>> ParseAndGroupRows(
        string projectId,
        IReadOnlyList<StoredTopologyNodeRow> rows,
        out bool hasRoot)
    {
        hasRoot = false;
        var childrenByParent = new Dictionary<TopologyAddress, List<ParsedNodeRow>>();

        foreach (var row in rows)
        {
            if (!TopologyAddress.TryParse(row.Address, out var address))
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' contains invalid node address '{row.Address}'.");
            }

            if (row.ParentAddress is null)
            {
                ValidateRootRow(projectId, row, address, hasRoot);
                hasRoot = true;
                continue;
            }

            if (!TopologyAddress.TryParse(row.ParentAddress, out var parentAddress))
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' node '{row.Address}' has invalid parent '{row.ParentAddress}'.");
            }

            if (!childrenByParent.TryGetValue(parentAddress, out var list))
            {
                list = [];
                childrenByParent[parentAddress] = list;
            }

            list.Add(new ParsedNodeRow(address, row.Level, row.LocalIndex));
        }

        return childrenByParent;
    }

    private static void ValidateRootRow(
        string projectId,
        StoredTopologyNodeRow row,
        TopologyAddress address,
        bool alreadyHasRoot)
    {
        if (alreadyHasRoot || !address.IsRoot || row.Level != 0 || row.LocalIndex != 0)
        {
            throw new InvalidDataException($"Project '{projectId}' has corrupted ROOT row '{row.Address}'.");
        }
    }

    private static void PopulateChildren(
        string projectId,
        TopologyNodeBuilder parentBuilder,
        Dictionary<TopologyAddress, List<ParsedNodeRow>> childrenByParent)
    {
        if (!childrenByParent.TryGetValue(parentBuilder.Address, out var children))
        {
            return;
        }

        children.Sort(static (a, b) => a.LocalIndex.CompareTo(b.LocalIndex));

        for (var i = 0; i < children.Count; i++)
        {
            var row = children[i];
            var expectedIndex = i + 1;
            if (row.LocalIndex != expectedIndex)
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' under '{parentBuilder.Address}' expected contiguous index {expectedIndex}, got {row.LocalIndex}.");
            }

            TopologyNodeBuilder childBuilder;
            try
            {
                childBuilder = parentBuilder.AddChild();
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' violates topology constraints under '{parentBuilder.Address}': {ex.Message}",
                    ex);
            }

            if (row.Address != childBuilder.Address || row.Level != (int)childBuilder.Level)
            {
                throw new InvalidDataException(
                    $"Project '{projectId}' expected node '{childBuilder.Address}' (level {(int)childBuilder.Level}), got '{row.Address}' (level {row.Level}).");
            }

            PopulateChildren(projectId, childBuilder, childrenByParent);
        }
    }

    private readonly record struct ParsedNodeRow(TopologyAddress Address, int Level, int LocalIndex);
}
