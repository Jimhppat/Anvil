using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Anvil.Kernel.Topology;

namespace Anvil.Kernel.ChannelMapping;

/// <summary>已绑定运行时实例的逻辑通道条目。</summary>
public readonly record struct BoundChannel<TChannel>(ChannelId Id, TChannel Channel)
    where TChannel : notnull;

/// <summary>已装配运行时通道实例的纯只读映射表。</summary>
public sealed class BoundChannelMap<TChannel>
    where TChannel : notnull
{
    private readonly ImmutableArray<BoundChannel<TChannel>>[] _boundByFlatIndex;
    private readonly FrozenDictionary<ChannelId, TChannel> _channelById;

    internal BoundChannelMap(
        ChannelMap map,
        ImmutableArray<BoundChannel<TChannel>>[] boundByFlatIndex,
        ImmutableArray<BoundChannel<TChannel>> channels,
        FrozenDictionary<ChannelId, TChannel> channelById)
    {
        Map = map;
        _boundByFlatIndex = boundByFlatIndex;
        Channels = channels;
        _channelById = channelById;
    }

    public ChannelMap Map { get; }

    public TopologyTree Tree => Map.Tree;

    /// <summary>全部已装配的唯一通道条目（按标识排序）。</summary>
    public ImmutableArray<BoundChannel<TChannel>> Channels { get; }

    /// <summary>获取指定节点绑定的全部运行时通道。</summary>
    public ImmutableArray<BoundChannel<TChannel>> GetChannels(TopologyNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!Tree.OwnsNode(node))
        {
            throw new ArgumentException("节点不属于当前通道映射对应的拓扑树。", nameof(node));
        }

        return _boundByFlatIndex[node.FlatIndex];
    }

    /// <summary>按坐标获取节点绑定的全部运行时通道。</summary>
    public ImmutableArray<BoundChannel<TChannel>> GetChannels(TopologyAddress address) =>
        _boundByFlatIndex[Tree.GetNode(address).FlatIndex];

    /// <summary>按通道标识直接获取已装配的通道实例。</summary>
    public bool TryGetChannel(ChannelId channelId, [NotNullWhen(true)] out TChannel? channel)
    {
        ChannelId.EnsureNotEmpty(channelId, nameof(channelId));
        return _channelById.TryGetValue(channelId, out channel);
    }

    public TChannel GetChannel(ChannelId channelId) =>
        TryGetChannel(channelId, out var channel)
            ? channel
            : throw new KeyNotFoundException($"通道映射中不存在通道 {channelId}。");

    /// <summary>校验节点绑定关系后获取对应运行时通道。</summary>
    public bool TryGetChannel(
        TopologyAddress address,
        ChannelId channelId,
        [NotNullWhen(true)] out TChannel? channel)
    {
        ChannelId.EnsureNotEmpty(channelId, nameof(channelId));
        foreach (var entry in GetChannels(address))
        {
            if (entry.Id == channelId)
            {
                channel = entry.Channel;
                return true;
            }
        }

        channel = default;
        return false;
    }

    public TChannel GetChannel(TopologyAddress address, ChannelId channelId) =>
        TryGetChannel(address, channelId, out var channel)
            ? channel
            : throw new KeyNotFoundException($"节点 {address} 未绑定通道 {channelId}。");

    public ImmutableArray<TopologyNode> GetNodes(ChannelId channelId) => Map.GetNodes(channelId);

    public IEnumerable<TopologyNode> GetEnabledNodes(ChannelId channelId, TopologyState state) =>
        Map.GetEnabledNodes(channelId, state);
}
