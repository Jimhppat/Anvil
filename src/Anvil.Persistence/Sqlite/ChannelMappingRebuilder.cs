using System.Collections.Immutable;
using Anvil.Kernel.ChannelMapping;
using Anvil.Kernel.Topology;
using Anvil.Persistence.ChannelMapping;

namespace Anvil.Persistence.Sqlite;

internal sealed class StoredProjectChannelRow
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string ConfigJson { get; init; } = "";
}

internal sealed class StoredChannelMappingRow
{
    public string Address { get; init; } = "";
    public string ChannelId { get; init; } = "";
    public int SortOrder { get; init; }
}

/// <summary>校验通道配置与映射行并构建静态通道映射。</summary>
internal static class ChannelMappingRebuilder
{
    internal static ProjectChannelMapping BuildFromDefinitions(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<ProjectChannelDefinition> channels,
        IReadOnlyList<NodeChannelBinding> bindings)
    {
        var normalizedChannels = ValidateChannels(projectId, channels, out var channelIds);
        var map = BuildMapFromBindings(projectId, tree, channelIds, bindings);
        return new ProjectChannelMapping(projectId, normalizedChannels, map);
    }

    internal static ProjectChannelMapping Rebuild(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<StoredProjectChannelRow> channelRows,
        IReadOnlyList<StoredChannelMappingRow> mappingRows)
    {
        var normalizedChannels = ParseStoredChannels(projectId, channelRows, out var channelIds);
        var map = BuildMapFromStoredRows(projectId, tree, channelIds, mappingRows);
        return new ProjectChannelMapping(projectId, normalizedChannels, map);
    }

    private static ImmutableArray<ProjectChannelDefinition> ValidateChannels(
        string projectId,
        IReadOnlyList<ProjectChannelDefinition> channels,
        out HashSet<ChannelId> seenIds)
    {
        var normalized = ImmutableArray.CreateBuilder<ProjectChannelDefinition>(channels.Count);
        seenIds = new HashSet<ChannelId>(channels.Count);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in channels)
        {
            var def = raw ?? throw new ArgumentException("通道定义不能为空。", nameof(channels));
            if (def.Id.IsEmpty)
            {
                throw new ArgumentException("通道标识不能为空。", nameof(channels));
            }

            var trimmedName = SqliteTopologyDatabase.NormalizeRequiredText(def.Name, nameof(channels));
            var trimmedKind = SqliteTopologyDatabase.NormalizeRequiredText(def.Kind, nameof(channels));
            var trimmedConfig = SqliteTopologyDatabase.NormalizeRequiredText(def.ConfigJson, nameof(channels));

            if (!seenIds.Add(def.Id))
            {
                throw new InvalidOperationException($"项目 {projectId} 中已存在重复通道标识 {def.Id}。");
            }

            if (!seenNames.Add(trimmedName))
            {
                throw new InvalidOperationException($"项目 {projectId} 中已存在同名通道「{trimmedName}」。");
            }

            normalized.Add(new ProjectChannelDefinition(def.Id, trimmedName, trimmedKind, trimmedConfig));
        }

        return normalized.MoveToImmutable();
    }

    private static ChannelMap BuildMapFromBindings(
        string projectId,
        TopologyTree tree,
        HashSet<ChannelId> definedChannelIds,
        IReadOnlyList<NodeChannelBinding> bindings)
    {
        var builder = new ChannelMapBuilder(tree);
        var seenAddresses = new HashSet<TopologyAddress>(bindings.Count);

        foreach (var raw in bindings)
        {
            var binding = raw ?? throw new ArgumentException("节点绑定项不能为空。", nameof(bindings));
            ArgumentNullException.ThrowIfNull(binding.Channels, nameof(bindings));

            if (!seenAddresses.Add(binding.Address))
            {
                throw new InvalidOperationException($"项目 {projectId} 的节点 {binding.Address} 重复出现。");
            }

            foreach (var channelId in binding.Channels)
            {
                if (channelId.IsEmpty)
                {
                    throw new ArgumentException("通道标识不能为空。", nameof(bindings));
                }

                if (!definedChannelIds.Contains(channelId))
                {
                    throw new KeyNotFoundException($"项目 {projectId} 未定义通道 {channelId}。");
                }
            }

            builder.Bind(binding.Address, binding.Channels);
        }

        return builder.Build();
    }

    private static ImmutableArray<ProjectChannelDefinition> ParseStoredChannels(
        string projectId,
        IReadOnlyList<StoredProjectChannelRow> rows,
        out HashSet<ChannelId> seenIds)
    {
        var list = ImmutableArray.CreateBuilder<ProjectChannelDefinition>(rows.Count);
        seenIds = new HashSet<ChannelId>(rows.Count);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Id)
                || string.IsNullOrWhiteSpace(row.Name)
                || string.IsNullOrWhiteSpace(row.Kind)
                || string.IsNullOrWhiteSpace(row.ConfigJson))
            {
                throw new InvalidDataException($"项目 {projectId} 存在字段为空的通道记录。");
            }

            var id = new ChannelId(row.Id);
            var name = row.Name.Trim();
            if (!seenIds.Add(id) || !seenNames.Add(name))
            {
                throw new InvalidDataException($"项目 {projectId} 存在重复的通道标识或名称「{name}」。");
            }

            list.Add(new ProjectChannelDefinition(id, name, row.Kind.Trim(), row.ConfigJson.Trim()));
        }

        return list.MoveToImmutable();
    }

    private static ChannelMap BuildMapFromStoredRows(
        string projectId,
        TopologyTree tree,
        HashSet<ChannelId> definedChannelIds,
        IReadOnlyList<StoredChannelMappingRow> rows)
    {
        var grouped = GroupAndValidateStoredRows(projectId, tree, definedChannelIds, rows);
        var builder = new ChannelMapBuilder(tree);

        foreach (var (address, ordered) in grouped)
        {
            ordered.Sort(static (a, b) => a.SortOrder.CompareTo(b.SortOrder));
            EnsureContiguousOrder(projectId, address, ordered);

            try
            {
                builder.Bind(address, ordered.Select(static item => item.ChannelId));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                throw new InvalidDataException(
                    $"项目 {projectId} 节点 {address} 的通道映射损坏：{ex.Message}",
                    ex);
            }
        }

        return builder.Build();
    }

    private static Dictionary<TopologyAddress, List<(int SortOrder, ChannelId ChannelId)>> GroupAndValidateStoredRows(
        string projectId,
        TopologyTree tree,
        HashSet<ChannelId> definedChannelIds,
        IReadOnlyList<StoredChannelMappingRow> rows)
    {
        var grouped = new Dictionary<TopologyAddress, List<(int SortOrder, ChannelId ChannelId)>>();

        foreach (var row in rows)
        {
            if (!TopologyAddress.TryParse(row.Address, out var address)
                || address.IsRoot
                || !tree.Contains(address))
            {
                throw new InvalidDataException($"项目 {projectId} 包含非法映射节点坐标 {row.Address}。");
            }

            if (string.IsNullOrWhiteSpace(row.ChannelId))
            {
                throw new InvalidDataException($"项目 {projectId} 节点 {address} 包含空通道标识。");
            }

            var channelId = new ChannelId(row.ChannelId);
            if (!definedChannelIds.Contains(channelId))
            {
                throw new InvalidDataException($"项目 {projectId} 节点 {address} 引用了未定义通道 {channelId}。");
            }

            if (row.SortOrder is < 0 or >= ChannelMappingRules.MaxChannelsPerNode)
            {
                throw new InvalidDataException($"项目 {projectId} 节点 {address} 的通道序号 {row.SortOrder} 非法。");
            }

            if (!grouped.TryGetValue(address, out var list))
            {
                list = [];
                grouped[address] = list;
            }

            list.Add((row.SortOrder, channelId));
        }

        return grouped;
    }

    private static void EnsureContiguousOrder(
        string projectId,
        TopologyAddress address,
        List<(int SortOrder, ChannelId ChannelId)> ordered)
    {
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].SortOrder != i)
            {
                throw new InvalidDataException($"项目 {projectId} 节点 {address} 的通道排序序号不连续。");
            }
        }
    }
}
