using System.Collections.Immutable;

namespace Anvil.Kernel.ChannelMapping;

/// <summary>拓扑节点的静态通道映射状态标记。</summary>
public enum NodeChannelMappingKind : byte
{
    /// <summary>项目根节点，不参与通道映射。</summary>
    None = 0,

    /// <summary>未绑定任何通道的物理节点。</summary>
    Unmapped = 1,

    /// <summary>已绑定至少一条通道的物理节点。</summary>
    Mapped = 2,
}

/// <summary>单个拓扑节点的静态通道映射快照。</summary>
public readonly record struct NodeChannelMapping(
    NodeChannelMappingKind Kind,
    ImmutableArray<ChannelId> Channels)
{
    public bool IsMapped => Kind == NodeChannelMappingKind.Mapped;

    public bool IsUnmapped => Kind == NodeChannelMappingKind.Unmapped;

    public int ChannelCount => Channels.IsDefault ? 0 : Channels.Length;
}
