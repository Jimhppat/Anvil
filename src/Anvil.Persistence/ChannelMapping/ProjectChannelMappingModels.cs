using System.Collections.Immutable;
using Anvil.Kernel.ChannelMapping;
using Anvil.Kernel.Topology;

namespace Anvil.Persistence.ChannelMapping;

/// <summary>项目内的单个物理通道配置定义。</summary>
public sealed record ProjectChannelDefinition(
    ChannelId Id,
    string Name,
    string Kind,
    string ConfigJson = "{}");

/// <summary>单个拓扑节点对应的通道绑定输入。</summary>
public sealed record NodeChannelBinding(
    TopologyAddress Address,
    IReadOnlyList<ChannelId> Channels);

/// <summary>项目持久化的完整通道配置与静态映射。</summary>
public sealed record ProjectChannelMapping(
    string ProjectId,
    ImmutableArray<ProjectChannelDefinition> Channels,
    ChannelMap Map);

/// <summary>项目物理通道与拓扑映射仓储（支持停机覆盖保存）。</summary>
public interface IProjectChannelMappingStore
{
    /// <summary>事务覆盖保存项目的物理通道配置与映射表。</summary>
    Task<ProjectChannelMapping> SaveAsync(
        string projectId,
        TopologyTree tree,
        IReadOnlyList<ProjectChannelDefinition> channels,
        IReadOnlyList<NodeChannelBinding> bindings,
        CancellationToken cancellationToken = default);

    /// <summary>加载项目的物理通道配置与只读静态映射表。</summary>
    Task<ProjectChannelMapping> LoadAsync(
        string projectId,
        TopologyTree tree,
        CancellationToken cancellationToken = default);
}
