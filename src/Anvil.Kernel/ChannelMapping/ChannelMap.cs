using System.Collections.Frozen;
using System.Collections.Immutable;
using Anvil.Kernel.Topology;

namespace Anvil.Kernel.ChannelMapping;

/// <summary>绑定单棵拓扑树的纯静态通道映射表。</summary>
public sealed class ChannelMap
{
    private readonly NodeChannelMapping[] _mappingsByFlatIndex;
    private readonly FrozenDictionary<ChannelId, ImmutableArray<TopologyNode>> _nodesByChannel;

    internal ChannelMap(
        TopologyTree tree,
        NodeChannelMapping[] mappingsByFlatIndex,
        ImmutableArray<ChannelId> channels,
        FrozenDictionary<ChannelId, ImmutableArray<TopologyNode>> nodesByChannel,
        int mappedNodeCount,
        int unmappedNodeCount,
        int bindingCount)
    {
        Tree = tree;
        _mappingsByFlatIndex = mappingsByFlatIndex;
        Channels = channels;
        _nodesByChannel = nodesByChannel;
        MappedNodeCount = mappedNodeCount;
        UnmappedNodeCount = unmappedNodeCount;
        BindingCount = bindingCount;
    }

    public TopologyTree Tree { get; }

    /// <summary>映射中出现的全部唯一通道标识（按序排列）。</summary>
    public ImmutableArray<ChannelId> Channels { get; }

    public int MappedNodeCount { get; }

    public int UnmappedNodeCount { get; }

    public int BindingCount { get; }

    public NodeChannelMapping GetMapping(TopologyNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!Tree.OwnsNode(node))
        {
            throw new ArgumentException("节点不属于当前通道映射对应的拓扑树。", nameof(node));
        }

        return _mappingsByFlatIndex[node.FlatIndex];
    }

    public NodeChannelMapping GetMapping(TopologyAddress address) =>
        _mappingsByFlatIndex[Tree.GetNode(address).FlatIndex];

    public ImmutableArray<ChannelId> GetChannels(TopologyAddress address) =>
        GetMapping(address).Channels;

    public bool IsMapped(TopologyAddress address) => GetMapping(address).IsMapped;

    public bool IsUnmapped(TopologyAddress address) => GetMapping(address).IsUnmapped;

    public bool ContainsBinding(TopologyAddress address, ChannelId channelId)
    {
        ChannelId.EnsureNotEmpty(channelId, nameof(channelId));
        return GetChannels(address).Contains(channelId);
    }

    public bool ContainsChannel(ChannelId channelId)
    {
        ChannelId.EnsureNotEmpty(channelId, nameof(channelId));
        return _nodesByChannel.ContainsKey(channelId);
    }

    public bool TryGetNodes(ChannelId channelId, out ImmutableArray<TopologyNode> nodes)
    {
        ChannelId.EnsureNotEmpty(channelId, nameof(channelId));
        if (_nodesByChannel.TryGetValue(channelId, out nodes))
        {
            return true;
        }

        nodes = [];
        return false;
    }

    public ImmutableArray<TopologyNode> GetNodes(ChannelId channelId) =>
        TryGetNodes(channelId, out var nodes)
            ? nodes
            : throw new KeyNotFoundException($"通道映射中不存在通道 {channelId}。");

    /// <summary>判断通道是否被多个物理节点共享。</summary>
    public bool IsSharedChannel(ChannelId channelId) =>
        TryGetNodes(channelId, out var nodes) && nodes.Length > 1;

    /// <summary>按前序枚举已绑定通道的物理节点。</summary>
    public IEnumerable<TopologyNode> GetMappedNodes(TopologyLevel? level = null) =>
        EnumerateByKind(NodeChannelMappingKind.Mapped, level);

    /// <summary>按前序枚举未绑定通道的物理节点。</summary>
    public IEnumerable<TopologyNode> GetUnmappedNodes(TopologyLevel? level = null) =>
        EnumerateByKind(NodeChannelMappingKind.Unmapped, level);

    /// <summary>枚举指定通道下当前有效启用的拓扑节点。</summary>
    public IEnumerable<TopologyNode> GetEnabledNodes(ChannelId channelId, TopologyState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!ReferenceEquals(state.Tree, Tree))
        {
            throw new ArgumentException("传入的拓扑启停状态不属于当前映射的拓扑树。", nameof(state));
        }

        var nodes = GetNodes(channelId);
        return EnumerateEnabledNodes(nodes, state);
    }

    /// <summary>将外部提供的通道实例一次性装配为运行期只读映射。</summary>
    public BoundChannelMap<TChannel> Bind<TChannel>(Func<ChannelId, TChannel> resolver)
        where TChannel : notnull
    {
        ArgumentNullException.ThrowIfNull(resolver);

        var resolvedById = new Dictionary<ChannelId, BoundChannel<TChannel>>(Channels.Length);
        var distinctBound = ImmutableArray.CreateBuilder<BoundChannel<TChannel>>(Channels.Length);

        foreach (var channelId in Channels)
        {
            var instance = resolver(channelId);
            if (instance is null)
            {
                throw new InvalidOperationException($"通道 {channelId} 未能解析到有效的通道实例。");
            }

            var bound = new BoundChannel<TChannel>(channelId, instance);
            resolvedById.Add(channelId, bound);
            distinctBound.Add(bound);
        }

        var boundByFlatIndex = BuildBoundNodeArray(resolvedById);
        var instanceMap = resolvedById.ToFrozenDictionary(
            static pair => pair.Key,
            static pair => pair.Value.Channel);

        return new BoundChannelMap<TChannel>(
            this,
            boundByFlatIndex,
            distinctBound.MoveToImmutable(),
            instanceMap);
    }

    /// <summary>按字典将外部通道实例装配为运行期只读映射。</summary>
    public BoundChannelMap<TChannel> Bind<TChannel>(IReadOnlyDictionary<ChannelId, TChannel> channels)
        where TChannel : notnull
    {
        ArgumentNullException.ThrowIfNull(channels);
        return Bind(id => channels.TryGetValue(id, out var instance)
            ? instance
            : throw new KeyNotFoundException($"缺少通道 {id} 对应的运行时通道实例。"));
    }

    /// <summary>生成全部物理节点均未绑定通道的静态映射表。</summary>
    public static ChannelMap CreateAllUnmapped(TopologyTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return new ChannelMapBuilder(tree).Build();
    }

    private ImmutableArray<BoundChannel<TChannel>>[] BuildBoundNodeArray<TChannel>(
        Dictionary<ChannelId, BoundChannel<TChannel>> resolvedById)
        where TChannel : notnull
    {
        var result = new ImmutableArray<BoundChannel<TChannel>>[_mappingsByFlatIndex.Length];
        for (var i = 0; i < _mappingsByFlatIndex.Length; i++)
        {
            var ids = _mappingsByFlatIndex[i].Channels;
            if (ids.IsEmpty)
            {
                result[i] = [];
                continue;
            }

            var builder = ImmutableArray.CreateBuilder<BoundChannel<TChannel>>(ids.Length);
            foreach (var id in ids)
            {
                builder.Add(resolvedById[id]);
            }

            result[i] = builder.MoveToImmutable();
        }

        return result;
    }

    private IEnumerable<TopologyNode> EnumerateByKind(
        NodeChannelMappingKind kind,
        TopologyLevel? level)
    {
        if (level.HasValue)
        {
            TopologyRules.EnsureDefined(level.Value, nameof(level));
            if (level.Value == TopologyLevel.Project || !Tree.IsLevelEnabled(level.Value))
            {
                return [];
            }

            return EnumerateLevelByKind(level.Value, kind);
        }

        return EnumerateAllByKind(kind);
    }

    private IEnumerable<TopologyNode> EnumerateAllByKind(NodeChannelMappingKind kind)
    {
        foreach (var node in Tree.GetAllNodes())
        {
            if (_mappingsByFlatIndex[node.FlatIndex].Kind == kind)
            {
                yield return node;
            }
        }
    }

    private IEnumerable<TopologyNode> EnumerateLevelByKind(
        TopologyLevel level,
        NodeChannelMappingKind kind)
    {
        foreach (var node in Tree.GetNodes(level))
        {
            if (_mappingsByFlatIndex[node.FlatIndex].Kind == kind)
            {
                yield return node;
            }
        }
    }

    private static IEnumerable<TopologyNode> EnumerateEnabledNodes(
        ImmutableArray<TopologyNode> nodes,
        TopologyState state)
    {
        foreach (var node in nodes)
        {
            if (state.IsEnabled(node))
            {
                yield return node;
            }
        }
    }
}
