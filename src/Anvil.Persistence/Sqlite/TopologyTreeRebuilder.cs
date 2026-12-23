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
            throw new InvalidDataException($"项目 {projectId} 的 middle_levels 值 {rawMiddleLevels} 非法。");
        }

        if (rows.Count == 0)
        {
            throw new InvalidDataException($"项目 {projectId} 缺少拓扑节点记录。");
        }

        var childrenByParent = ParseAndGroupRows(projectId, rows, out var hasRoot);
        if (!hasRoot)
        {
            throw new InvalidDataException($"项目 {projectId} 缺少 ROOT 拓扑根节点记录。");
        }

        var builder = new TopologyBuilder(middleLevels);
        PopulateChildren(projectId, builder.Root, childrenByParent);
        var tree = builder.Build();

        // 若存在孤儿行或断链环，重建节点数会少于数据库总行数。
        if (tree.TotalNodeCount != rows.Count)
        {
            throw new InvalidDataException(
                $"项目 {projectId} 存在 {rows.Count - tree.TotalNodeCount} 条断链或孤儿拓扑节点记录。");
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
                throw new InvalidDataException($"项目 {projectId} 包含非法节点坐标 {row.Address}。");
            }

            if (row.ParentAddress is null)
            {
                ValidateRootRow(projectId, row, address, hasRoot);
                hasRoot = true;
                continue;
            }

            if (!TopologyAddress.TryParse(row.ParentAddress, out var parentAddress))
            {
                throw new InvalidDataException($"项目 {projectId} 节点 {row.Address} 的父坐标 {row.ParentAddress} 非法。");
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
            throw new InvalidDataException($"项目 {projectId} 的 ROOT 根节点记录 {row.Address} 已损坏。");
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
                    $"项目 {projectId} 在 {parentBuilder.Address} 下期望连续序号 {expectedIndex}，实际为 {row.LocalIndex}。");
            }

            TopologyNodeBuilder childBuilder;
            try
            {
                childBuilder = parentBuilder.AddChild();
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidDataException(
                    $"项目 {projectId} 在 {parentBuilder.Address} 下的子节点违反拓扑约束：{ex.Message}",
                    ex);
            }

            if (row.Address != childBuilder.Address || row.Level != (int)childBuilder.Level)
            {
                throw new InvalidDataException(
                    $"项目 {projectId} 期望节点 {childBuilder.Address}（层级 {(int)childBuilder.Level}），实际为 {row.Address}（层级 {row.Level}）。");
            }

            PopulateChildren(projectId, childBuilder, childrenByParent);
        }
    }

    private readonly record struct ParsedNodeRow(TopologyAddress Address, int Level, int LocalIndex);
}
