using System.Collections.Frozen;
using System.Collections.Immutable;
using Anvil.Kernel.Topology;

namespace Anvil.Kernel.ChannelMapping;

/// <summary>静态通道映射构建器（执行节点、去重与上限校验）。</summary>
public sealed class ChannelMapBuilder
{
    private readonly List<ChannelId>?[] _channelsByFlatIndex;
    private readonly HashSet<ChannelId>?[] _channelSetsByFlatIndex;

    public ChannelMapBuilder(TopologyTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        Tree = tree;
        _channelsByFlatIndex = new List<ChannelId>?[tree.TotalNodeCount];
        _channelSetsByFlatIndex = new HashSet<ChannelId>?[tree.TotalNodeCount];
    }

    public TopologyTree Tree { get; }

    public int MappedNodeCount { get; private set; }

    /// <summary>为单个物理节点绑定一条通道。</summary>
    public ChannelMapBuilder Bind(TopologyAddress address, ChannelId channelId)
    {
        ChannelId.EnsureNotEmpty(channelId, nameof(channelId));
        return Bind(address, [channelId]);
    }

    /// <summary>为单个物理节点批量绑定通道（同节点禁止重复）。</summary>
    public ChannelMapBuilder Bind(TopologyAddress address, IEnumerable<ChannelId> channelIds)
    {
        ArgumentNullException.ThrowIfNull(channelIds);

        var node = ResolvePhysicalNode(address);
        var batch = ValidateBatch(node, channelIds);
        AppendValidatedBatch(node.FlatIndex, batch);
        return this;
    }

    /// <summary>生成纯静态不可变通道映射快照。</summary>
    public ChannelMap Build()
    {
        var mappings = new NodeChannelMapping[Tree.TotalNodeCount];
        var reverseLists = new Dictionary<ChannelId, List<TopologyNode>>();
        var mappedTotal = 0;
        var unmappedTotal = 0;
        var bindingTotal = 0;

        foreach (var node in Tree.GetAllNodes())
        {
            if (node.IsRoot)
            {
                mappings[node.FlatIndex] = new NodeChannelMapping(NodeChannelMappingKind.None, []);
                continue;
            }

            var list = _channelsByFlatIndex[node.FlatIndex];
            if (list is null || list.Count == 0)
            {
                mappings[node.FlatIndex] = new NodeChannelMapping(NodeChannelMappingKind.Unmapped, []);
                unmappedTotal++;
                continue;
            }

            var frozenIds = list.ToImmutableArray();
            mappings[node.FlatIndex] = new NodeChannelMapping(NodeChannelMappingKind.Mapped, frozenIds);
            mappedTotal++;
            bindingTotal += frozenIds.Length;
            AddReverseEntries(reverseLists, frozenIds, node);
        }

        var distinctChannels = reverseLists.Keys.Order().ToImmutableArray();
        var reverseIndex = reverseLists.ToFrozenDictionary(
            static pair => pair.Key,
            static pair => pair.Value.ToImmutableArray());

        return new ChannelMap(
            Tree,
            mappings,
            distinctChannels,
            reverseIndex,
            mappedTotal,
            unmappedTotal,
            bindingTotal);
    }

    private TopologyNode ResolvePhysicalNode(TopologyAddress address)
    {
        if (!address.Level.IsPhysical())
        {
            throw new InvalidOperationException($"禁止为项目根节点 {address} 绑定通道。");
        }

        return Tree.TryGetNode(address, out var node)
            ? node
            : throw new KeyNotFoundException($"当前项目拓扑树中不存在节点 {address}。");
    }

    private List<ChannelId> ValidateBatch(TopologyNode node, IEnumerable<ChannelId> channelIds)
    {
        var existingSet = _channelSetsByFlatIndex[node.FlatIndex];
        var existingCount = _channelsByFlatIndex[node.FlatIndex]?.Count ?? 0;
        var batch = new List<ChannelId>();
        var batchSet = new HashSet<ChannelId>();

        foreach (var channelId in channelIds)
        {
            ChannelId.EnsureNotEmpty(channelId, nameof(channelIds));

            if (!batchSet.Add(channelId) || (existingSet is not null && existingSet.Contains(channelId)))
            {
                throw new InvalidOperationException(
                    $"节点 {node.Address} 禁止重复绑定通道 {channelId}。");
            }

            if (existingCount + batch.Count >= ChannelMappingRules.MaxChannelsPerNode)
            {
                throw new InvalidOperationException(
                    $"节点 {node.Address} 最多绑定 {ChannelMappingRules.MaxChannelsPerNode} 条通道。");
            }

            batch.Add(channelId);
        }

        if (batch.Count == 0)
        {
            throw new ArgumentException($"节点 {node.Address} 至少需要提供 1 条通道。", nameof(channelIds));
        }

        return batch;
    }

    private void AppendValidatedBatch(int flatIndex, List<ChannelId> batch)
    {
        var list = _channelsByFlatIndex[flatIndex];
        var set = _channelSetsByFlatIndex[flatIndex];
        if (list is null)
        {
            list = new List<ChannelId>(batch.Count);
            set = new HashSet<ChannelId>(batch.Count);
            _channelsByFlatIndex[flatIndex] = list;
            _channelSetsByFlatIndex[flatIndex] = set;
            MappedNodeCount++;
        }

        list.AddRange(batch);
        set!.UnionWith(batch);
    }

    private static void AddReverseEntries(
        Dictionary<ChannelId, List<TopologyNode>> reverseLists,
        ImmutableArray<ChannelId> channelIds,
        TopologyNode node)
    {
        foreach (var channelId in channelIds)
        {
            if (!reverseLists.TryGetValue(channelId, out var nodes))
            {
                nodes = [];
                reverseLists.Add(channelId, nodes);
            }

            nodes.Add(node);
        }
    }
}
